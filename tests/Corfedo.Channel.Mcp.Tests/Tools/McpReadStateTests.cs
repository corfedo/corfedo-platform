using static Corfedo.Channel.Mcp.Tests.Fixtures.McpHttp;
using Corfedo.Features.Search.Reads;
using Corfedo.Testing.Postgres;
using Microsoft.EntityFrameworkCore;
using static Corfedo.Channel.Mcp.Tests.Fixtures.McpText;

namespace Corfedo.Channel.Mcp.Tests.Tools;

[Trait("Category", "Integration")]
public sealed class McpReadStateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Warm calls of every read tool make no database command in the MCP channel or the Gateway. After a catalogue, access or
    // connection change the stores refresh in the background: concurrent calls of several actors succeed and issue no
    // request commands.
    [Fact]
    public async Task Warm_reads_issue_no_database_commands_and_changes_refresh_in_the_background()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.AnswerReads();
        var identity = f.Serving.Forge.Identity;
        await using var world = await OAuthWorld.CreateAsync(identity);
        var issuer = await IssuerAsync(world);
        var actors = new List<Guid> { identity.Actor };
        actors.AddRange(await f.AddAdministratorsAsync(7));
        var connections = new List<IssuedConnection>();
        foreach (var actor in actors) connections.Add(await AuthorizeAsync(world, issuer, identity.Tenant, actor: actor));
        await f.Serving.Forge.WaitForReadStateAsync();
        var ingress = new DatabaseCommandCapture();
        var server = await McpTestServer.StartAsync(world, f, true, ingress);
        var clients = connections.Select(connection => McpHttp.Client(server, connection.AccessToken)).ToArray();
        try
        {
            var name = await f.RepositoryNameAsync();
            await SearchWorld.WarmAsync(f);
            await Task.WhenAll(clients.Select(client => ReadEveryKindAsync(client, name)));
            ingress.Reset(); f.Commands.Reset();
            await ReadEveryKindAsync(clients[0], name);
            Assert.Empty(ingress.Commands); SearchWorld.AssertWarm(f);

            // Catalogue: a rename reaches the Gateway's authorization and routing state through background refreshes.
            ingress.Reset(); f.Commands.Reset();
            await using (var db = identity.TenantDb())
            {
                (await db.Repositories.SingleAsync(x => x.RepositoryId == f.Serving.RepositoryId, Ct)).CurrentName = "owner/renamed";
                await db.SaveAuthorityAsync();
            }
            name = await f.RepositoryNameAsync(); Assert.EndsWith("/owner/renamed", name);
            await f.Serving.Forge.WaitForFeedAsync();
            await Task.WhenAll(clients.Select(client => ReadEveryKindAsync(client, name)));
            Assert.Empty(ingress.Commands); SearchWorld.AssertWarm(f); Assert.NotEqual(0, f.Commands.BackgroundTransactionCommits);

            // Access: a membership change rebuilds the Gateway's authorization and reloads every held connection of the tenant.
            ingress.Reset(); f.Commands.Reset();
            await f.AddAdministratorsAsync(1);
            await server.WaitForFeedAsync(); await f.Serving.Forge.WaitForFeedAsync();
            await Task.WhenAll(clients.Select(client => ReadEveryKindAsync(client, name)));
            Assert.Empty(ingress.Commands); SearchWorld.AssertWarm(f);
            Assert.Equal(clients.Length, ingress.BackgroundTransactionCommits); Assert.NotEqual(0, f.Commands.BackgroundTransactionCommits);

            // Connection: a token refresh reloads that connection.
            ingress.Reset(); f.Commands.Reset();
            using (var refreshClient = issuer.Client())
            {
                var refreshed = await OAuthClient.RefreshAsync(refreshClient, connections[0].RefreshToken, OAuthWorld.ClientId("mcp-native"));
                Assert.True(refreshed.Succeeded, refreshed.Error);
                clients[0].DefaultRequestHeaders.Authorization = new("Bearer", refreshed.AccessToken);
            }
            await server.WaitForFeedAsync();
            await Task.WhenAll(clients.Select(client => ReadEveryKindAsync(client, name)));
            Assert.Empty(ingress.Commands); SearchWorld.AssertWarm(f); Assert.Equal(1, ingress.BackgroundTransactionCommits);
        }
        finally
        {
            foreach (var client in clients) client.Dispose();
        }
    }

    // During a publish beside the serving build, the placement changes it makes and the end of retention, reads of the cut-over
    // repository and of an unrelated repository on the same nodes succeed while both replicas of each stay eligible. A file read
    // in flight from before the publish completes on its build after retention ends. Tree pages started before the publish continue on
    // their build while it is retained and are stale afterwards.
    [Fact]
    public async Task Reads_stay_available_and_pages_keep_their_build_across_cutover()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.AnswerReads();
        var unrelated = await f.PublishOtherRepositoryAsync();
        var identity = f.Serving.Forge.Identity;
        await using var world = await OAuthWorld.CreateAsync(identity);
        var issuer = await IssuerAsync(world); var issued = await AuthorizeAsync(world, issuer, identity.Tenant);
        var server = await McpTestServer.StartAsync(world, f, true);
        using var client = McpHttp.Client(server, issued.AccessToken);
        var name = await f.RepositoryNameAsync();
        var other = Assert.Single(Names(Text(await CallAsync(client, "list_repositories"))), x => x != name);
        var previous = (await f.PrepareAsync()).Repositories.Single();
        async Task AvailableAsync()
        {
            foreach (var repository in new[] { name, other })
                Assert.NotEmpty(Source(Text(await CallAsync(client, "read_file", new { repository, path = "src/code.cs" }))));
            var routes = await f.Serving.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead { RepositoryIds = [f.Serving.RepositoryId, unrelated] }, Ct);
            Assert.Equal(2, routes.Repositories.Count); Assert.All(routes.Repositories, route => Assert.Equal(2, route.Replicas.Count));
        }

        var firstTree = Text(await CallAsync(client, "list_tree", new { repository = name, directory = "src", limit = 2 }));
        Assert.Equal(previous.Revision![..12], Assert.Single(Headers(firstTree)).Revision);
        var tree = new { repository = name, directory = "src", limit = 2, continuation = Continuation(firstTree)! };
        var held = f.HoldFirstRead(previous.BuildId!.Value);
        var inflight = CallAsync(client, "read_file", new { repository = name, path = "src/code.cs" });
        await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        // Database time after the held read's admission; its retention ends here once the publish has passed it.
        var admitted = await f.DatabaseNowAsync();
        await AvailableAsync();

        // The target build is placed beside the serving build on both nodes, reported ready and published.
        f.Serving.Forge.Commit = new('b', 40);
        var next = await f.Serving.AcceptAsync(); Assert.True(await f.ReconcileAsync(next)); await AvailableAsync();
        await f.ReadyAsync(); await AvailableAsync();
        Assert.True(await f.PublishAsync(next)); await AvailableAsync();
        await f.ReadyAsync(); await f.Serving.Forge.WaitForReadStateAsync(); await AvailableAsync();
        var current = (await f.PrepareAsync()).Repositories.Single(); Assert.NotEqual(previous.Revision, current.Revision);
        var nextTree = Text(await CallAsync(client, "list_tree", tree));
        Assert.Equal(previous.Revision[..12], Assert.Single(Headers(nextTree)).Revision); Assert.Equal(["zz.cs"], Names(nextTree));

        // Retention ends: the Gateway stops resolving the replaced build while its placements stay for the read deadline.
        await f.RetainUntilAsync(admitted); await AvailableAsync();
        held.Release.SetResult();
        Assert.Equal(previous.Revision[..12], Assert.Single(Headers(Text(await inflight))).Revision);
        // After the read deadline the replaced build's placements leave both nodes.
        await f.RetainUntilAsync((await f.DatabaseNowAsync()).AddSeconds(-61));
        Assert.True(await f.ReconcileAsync(next)); await f.ReadyAsync(); await f.Serving.Forge.WaitForReadStateAsync(); await AvailableAsync();
        var staleTree = Failure(await CallAsync(client, "list_tree", tree));
        Assert.Equal(("stale_revision", current.Revision![..12]), (staleTree.Code, staleTree.CurrentRevision));
    }

    // A repository resolves by its canonical name or, case-insensitively, by a current name exactly one authorized repository has.
    // A shared current name is ambiguous and lists the canonical candidates; an unknown name and a former name are not found, with readable
    // names that contain their last segment as candidates.
    [Fact]
    public async Task Repository_names_resolve_canonically_or_by_unique_current_name()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.AnswerReads();
        var other = await f.PublishOtherRepositoryAsync();
        var identity = f.Serving.Forge.Identity;
        await using var world = await OAuthWorld.CreateAsync(identity);
        var issuer = await IssuerAsync(world); var issued = await AuthorizeAsync(world, issuer, identity.Tenant);
        var server = await McpTestServer.StartAsync(world, f, true);
        using var client = McpHttp.Client(server, issued.AccessToken);
        var canonical = await f.RepositoryNameAsync();
        string current;
        await using (var db = identity.TenantDb()) current = (await db.Repositories.SingleAsync(x => x.RepositoryId == f.Serving.RepositoryId, Ct)).CurrentName;
        foreach (var repository in new[] { canonical, current.ToUpperInvariant() })
            Assert.Equal(canonical, Assert.Single(Headers(Text(await CallAsync(client, "read_file", new { repository, path = "src/code.cs" })))).Repository);

        // The other repository takes the same current name on another forge. A forge origin is immutable once discovered, so the
        // test moves it directly and announces the rename through the tracked write.
        await using (var db = identity.TenantDb())
        {
            await db.Repositories.Where(x => x.RepositoryId == other)
                .ExecuteUpdateAsync(update => update.SetProperty(x => x.ForgeOrigin, "https://git.example:8443/forge"), Ct);
            (await db.Repositories.SingleAsync(x => x.RepositoryId == other, Ct)).CurrentName = current;
            await db.SaveAuthorityAsync();
        }
        await f.Serving.Forge.WaitForFeedAsync();
        var failure = Failure(await CallAsync(client, "read_file", new { repository = current, path = "src/code.cs" }));
        Assert.Equal("ambiguous_repository", failure.Code);
        Assert.Equal(new[] { "git.example:8443/forge/" + current, canonical }.Order(StringComparer.Ordinal), failure.Candidates);

        // After a rename only the current name resolves; the former name fails like a name that never existed and suggests the repository
        // that now has its last segment.
        await using (var db = identity.TenantDb())
        {
            (await db.Repositories.SingleAsync(x => x.RepositoryId == f.Serving.RepositoryId, Ct)).CurrentName = "owner/renamed";
            await db.SaveAuthorityAsync();
        }
        await f.Serving.Forge.WaitForFeedAsync();
        var former = Failure(await CallAsync(client, "read_file", new { repository = canonical, path = "src/code.cs" }));
        var unknown = Failure(await CallAsync(client, "read_file", new { repository = "github.com/owner/missing", path = "src/code.cs" }));
        Assert.Equal(("repository_not_found", unknown.Message), (former.Code, former.Message));
        Assert.Equal(["git.example:8443/forge/" + current], former.Candidates);
        Assert.Equal(("repository_not_found", null), (unknown.Code, unknown.Candidates));
        Assert.NotEmpty(Source(Text(await CallAsync(client, "read_file", new { repository = "owner/renamed", path = "src/code.cs" }))));
    }

    private static async Task ReadEveryKindAsync(HttpClient client, string repository)
    {
        Assert.NotEmpty(Names(Text(await CallAsync(client, "list_repositories"))));
        Assert.StartsWith("status: complete\n", Text(await CallAsync(client, "search_code", new { query = "HttpClientFactory" })));
        Assert.NotEmpty(Paths(Text(await CallAsync(client, "search_code", new { query = "\"needle\"" }))));
        Assert.NotEmpty(Source(Text(await CallAsync(client, "read_file", new { repository, path = "src/code.cs" }))));
        Assert.NotEmpty(Names(Text(await CallAsync(client, "list_tree", new { repository, directory = "src" }))));
    }
}
