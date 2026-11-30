using System.Text;
using static Corfedo.Channel.Api.Tests.Fixtures.PublicApiServer;
using System.Net;
using System.Net.Http.Json;
using Corfedo.Features.Search.Reads;
using Corfedo.Testing.Postgres;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Api.Tests.Endpoints;

[Trait("Category", "Integration")]
public sealed class PublicReadStateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Warm reads of every kind make no database command in the API channel or the Gateway. After a catalogue, access or
    // connection change the stores refresh in the background: concurrent reads of several actors succeed and issue no
    // request commands.
    [Fact]
    public async Task Warm_reads_issue_no_database_commands_and_changes_refresh_in_the_background()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.AnswerReads();
        var identity = f.Serving.Forge.Identity;
        await using var world = await OAuthWorld.CreateAsync(identity);
        await world.RegisterClientAsync();
        var issuer = await world.StartIssuerAsync();
        var actors = new List<Guid> { identity.Actor };
        actors.AddRange(await f.AddAdministratorsAsync(7));
        var connections = new List<IssuedConnection>();
        foreach (var actor in actors) connections.Add(await Flows.AuthorizeAsync(world, issuer, identity.Tenant, actor: actor));
        await f.Serving.Forge.WaitForReadStateAsync();
        var ingress = new DatabaseCommandCapture(); var api = await StartAsync(world, f, true, ingress);
        var clients = connections.Select(connection =>
        {
            var client = api.Client(); client.DefaultRequestHeaders.Authorization = new("Bearer", connection.AccessToken);
            return client;
        }).ToArray();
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
            await api.WaitForFeedAsync(); await f.Serving.Forge.WaitForFeedAsync();
            await Task.WhenAll(clients.Select(client => ReadEveryKindAsync(client, name)));
            Assert.Empty(ingress.Commands); SearchWorld.AssertWarm(f);
            Assert.Equal(clients.Length, ingress.BackgroundTransactionCommits); Assert.NotEqual(0, f.Commands.BackgroundTransactionCommits);

            // Connection: a token refresh reloads that connection.
            ingress.Reset(); f.Commands.Reset();
            using (var refreshClient = issuer.Client())
            {
                var refreshed = await OAuthClient.RefreshAsync(refreshClient, connections[0].RefreshToken);
                Assert.True(refreshed.Succeeded, refreshed.Error);
                clients[0].DefaultRequestHeaders.Authorization = new("Bearer", refreshed.AccessToken);
            }
            await api.WaitForFeedAsync();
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
    // in flight from before the publish completes on its build after retention ends. Tree and symbol pages started before the
    // publish continue on their build while it is retained, with or without its revision, and are stale afterwards.
    [Fact]
    public async Task Reads_stay_available_and_pages_keep_their_build_across_cutover()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.AnswerReads();
        var unrelated = await f.PublishOtherRepositoryAsync();
        var identity = f.Serving.Forge.Identity;
        await using var world = await OAuthWorld.CreateAsync(identity);
        await world.RegisterClientAsync();
        var issuer = await world.StartIssuerAsync(); var issued = await Flows.AuthorizeAsync(world, issuer, identity.Tenant);
        var api = await StartAsync(world, f, true, new DatabaseCommandCapture());
        using var client = api.Client(); client.DefaultRequestHeaders.Authorization = new("Bearer", issued.AccessToken);
        var name = await f.RepositoryNameAsync();
        var other = (await GetAsync<Api.RepositoryPage>(client, "repositories")).Repositories.Single(x => x.RepositoryId == unrelated.ToString()).Name;
        var previous = (await f.PrepareAsync()).Repositories.Single();
        async Task AvailableAsync()
        {
            foreach (var repository in new[] { name, other })
                Assert.Equal(Api.CodeReadStatus.Found, (await PostAsync<Api.CodeFileResult>(client, "code/file", new Api.ReadCodeFile { Repository = repository, Path = "src/code.cs" })).Status);
            var routes = await f.Serving.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead { RepositoryIds = [f.Serving.RepositoryId, unrelated] }, Ct);
            Assert.Equal(2, routes.Repositories.Count); Assert.All(routes.Repositories, route => Assert.Equal(2, route.Replicas.Count));
        }

        var pages = new List<(Api.ListCodeTree Tree, Api.ListCodeSymbols Symbols)>();
        foreach (var revision in new[] { null, previous.Revision![..7] })
        {
            var tree = new Api.ListCodeTree { Repository = name, Directory = "src", Revision = revision, PageSize = 2 };
            var symbols = new Api.ListCodeSymbols { Repository = name, Path = "src/z.cs", Revision = revision, PageSize = 2 };
            var firstTree = await PostAsync<Api.CodeTreePage>(client, "code/tree", tree);
            var firstSymbols = await PostAsync<Api.CodeSymbolPage>(client, "code/symbols", symbols);
            Assert.Equal((previous.Revision, previous.Revision), (firstTree.Revision, firstSymbols.Revision));
            pages.Add((tree with { Continuation = firstTree.Continuation }, symbols with { Continuation = firstSymbols.Continuation }));
        }
        var held = f.HoldFirstRead(previous.BuildId!.Value);
        var inflight = PostAsync<Api.CodeFileResult>(client, "code/file", new Api.ReadCodeFile { Repository = name, Path = "src/code.cs", DeadlineMilliseconds = 60_000 });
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
        // During retention a read with the replaced revision returns that build's content; without a revision, the serving build's.
        var retained = await PostAsync<Api.CodeFileResult>(client, "code/file", new Api.ReadCodeFile { Repository = name, Path = "src/code.cs", Revision = previous.Revision![..7] });
        Assert.Equal((Api.CodeReadStatus.Found, previous.Revision, SearchWorld.CallFixture.HeldBuildText), (retained.Status, retained.Revision, Encoding.UTF8.GetString(retained.Content)));
        var serving = await PostAsync<Api.CodeFileResult>(client, "code/file", new Api.ReadCodeFile { Repository = name, Path = "src/code.cs" });
        Assert.Equal((Api.CodeReadStatus.Found, current.Revision, "0123456789ab"), (serving.Status, serving.Revision, Encoding.UTF8.GetString(serving.Content)));
        foreach (var (tree, symbols) in pages)
        {
            var nextTree = await PostAsync<Api.CodeTreePage>(client, "code/tree", tree);
            Assert.Equal((Api.CodeReadStatus.Found, previous.Revision), (nextTree.Status, nextTree.Revision)); Assert.Equal("src/zz.cs", Assert.Single(nextTree.Entries).Path);
            var nextSymbols = await PostAsync<Api.CodeSymbolPage>(client, "code/symbols", symbols);
            Assert.Equal((Api.CodeReadStatus.Found, previous.Revision), (nextSymbols.Status, nextSymbols.Revision)); Assert.Equal(2, nextSymbols.Symbols.Count);
        }

        // Retention ends: the Gateway stops resolving the replaced build while its placements stay for the read deadline.
        await f.RetainUntilAsync(admitted); await AvailableAsync();
        var replaced = await PostAsync<Api.CodeFileResult>(client, "code/file", new Api.ReadCodeFile { Repository = name, Path = "src/code.cs", Revision = previous.Revision });
        Assert.Equal((Api.CodeReadStatus.Stale, null, current.Revision), (replaced.Status, replaced.Revision, replaced.CurrentRevision)); Assert.Empty(replaced.Content);
        held.Release.SetResult();
        var completed = await inflight;
        Assert.Equal((Api.CodeReadStatus.Found, previous.Revision), (completed.Status, completed.Revision));
        // After the read deadline the replaced build's placements leave both nodes.
        await f.RetainUntilAsync((await f.DatabaseNowAsync()).AddSeconds(-61));
        Assert.True(await f.ReconcileAsync(next)); await f.ReadyAsync(); await f.Serving.Forge.WaitForReadStateAsync(); await AvailableAsync();
        foreach (var (tree, symbols) in pages)
        {
            var staleTree = await PostAsync<Api.CodeTreePage>(client, "code/tree", tree);
            Assert.Equal((Api.CodeReadStatus.Stale, null, current.Revision, null), (staleTree.Status, staleTree.Revision, staleTree.CurrentRevision, staleTree.Continuation));
            Assert.Empty(staleTree.Entries);
            var staleSymbols = await PostAsync<Api.CodeSymbolPage>(client, "code/symbols", symbols);
            Assert.Equal((Api.CodeReadStatus.Stale, null, current.Revision, null), (staleSymbols.Status, staleSymbols.Revision, staleSymbols.CurrentRevision, staleSymbols.Continuation));
            Assert.Empty(staleSymbols.Symbols);
        }
    }

    // A repository resolves by its canonical name or, case-insensitively, by a current name exactly one authorized repository has.
    // A shared current name is ambiguous and lists the canonical candidates; an unknown name and a former name are not found.
    [Fact]
    public async Task Repository_names_resolve_canonically_or_by_unique_current_name()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.AnswerReads();
        var other = await f.PublishOtherRepositoryAsync();
        var identity = f.Serving.Forge.Identity;
        await using var world = await OAuthWorld.CreateAsync(identity);
        await world.RegisterClientAsync();
        var issuer = await world.StartIssuerAsync(); var issued = await Flows.AuthorizeAsync(world, issuer, identity.Tenant);
        var api = await StartAsync(world, f, true, new DatabaseCommandCapture());
        using var client = api.Client(); client.DefaultRequestHeaders.Authorization = new("Bearer", issued.AccessToken);
        var canonical = await f.RepositoryNameAsync();
        string current;
        await using (var db = identity.TenantDb()) current = (await db.Repositories.SingleAsync(x => x.RepositoryId == f.Serving.RepositoryId, Ct)).CurrentName;
        Assert.EndsWith("/" + current, canonical);
        foreach (var name in new[] { canonical, canonical.ToUpperInvariant(), current.ToUpperInvariant() })
        {
            var read = await PostAsync<Api.CodeFileResult>(client, "code/file", new Api.ReadCodeFile { Repository = name, Path = "src/code.cs" });
            Assert.Equal((Api.CodeReadStatus.Found, canonical), (read.Status, read.Repository));
        }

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
        var ambiguous = await FailAsync(client, new Api.ReadCodeFile { Repository = current, Path = "src/code.cs" }, HttpStatusCode.BadRequest);
        Assert.Equal("ambiguous_repository", ambiguous.Code);
        Assert.Equal(new[] { "git.example:8443/forge/" + current, canonical }.Order(StringComparer.Ordinal), ambiguous.Candidates);
        Assert.Equal(Api.CodeReadStatus.Found, (await PostAsync<Api.CodeFileResult>(client, "code/file",
            new Api.ReadCodeFile { Repository = "git.example:8443/forge/" + current, Path = "src/code.cs" })).Status);

        // After a rename only the current name resolves; the former name fails like a name that never existed and suggests the repository
        // that now has its last segment.
        await using (var db = identity.TenantDb())
        {
            (await db.Repositories.SingleAsync(x => x.RepositoryId == f.Serving.RepositoryId, Ct)).CurrentName = "owner/renamed";
            await db.SaveAuthorityAsync();
        }
        await f.Serving.Forge.WaitForFeedAsync();
        var former = await FailAsync(client, new Api.ReadCodeFile { Repository = canonical, Path = "src/code.cs" }, HttpStatusCode.NotFound);
        var unknown = await FailAsync(client, new Api.ReadCodeFile { Repository = "github.com/owner/missing", Path = "src/code.cs" }, HttpStatusCode.NotFound);
        Assert.Equal(("repository_not_found", unknown.Message), (former.Code, former.Message));
        Assert.Equal(["git.example:8443/forge/" + current], former.Candidates);
        Assert.Equal("repository_not_found", unknown.Code);
        Assert.Empty(unknown.Candidates!);
        Assert.Equal(Api.CodeReadStatus.Found, (await PostAsync<Api.CodeFileResult>(client, "code/file",
            new Api.ReadCodeFile { Repository = "owner/renamed", Path = "src/code.cs" })).Status);
    }

    private static async Task ReadEveryKindAsync(HttpClient client, string repository)
    {
        Assert.NotEmpty((await GetAsync<Api.RepositoryPage>(client, "repositories")).Repositories);
        Assert.Equal(Api.CodeSearchStatus.Complete, (await PostAsync<Api.CodeSearchPage>(client, "search", new Api.SearchCode { Query = "HttpClientFactory" })).Status);
        Assert.NotEmpty((await PostAsync<Api.CodeSearchPage>(client, "search", new Api.SearchCode { Query = "\"needle\"" })).Results);
        Assert.NotEmpty((await PostAsync<Api.CodeSymbolLookupPage>(client, "symbols/lookup", new Api.LookupCodeSymbols { Name = "Example" })).Matches);
        Assert.Equal(Api.CodeReadStatus.Found, (await PostAsync<Api.CodeFileResult>(client, "code/file", new Api.ReadCodeFile { Repository = repository, Path = "src/code.cs" })).Status);
        Assert.Equal(Api.CodeReadStatus.Found, (await PostAsync<Api.CodeTreePage>(client, "code/tree", new Api.ListCodeTree { Repository = repository, Directory = "src" })).Status);
        Assert.Equal(Api.CodeReadStatus.Found, (await PostAsync<Api.CodeSymbolPage>(client, "code/symbols", new Api.ListCodeSymbols { Repository = repository, Path = "src/z.cs" })).Status);
        Assert.Equal(Api.CodeReadStatus.Found, (await PostAsync<Api.CodeChunkResult>(client, "code/chunks",
            new Api.ReadCodeChunks { Repository = repository, Path = "src/code.cs", Spans = [new() { Start = "0", End = "6" }] })).Status);
    }

    private static async Task<T> GetAsync<T>(HttpClient client, string path)
    {
        using var response = await client.GetAsync("/api/v1/" + path, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<T>(ApiJson.Options, Ct))!;
    }

    private static async Task<Api.ApiFailure> FailAsync(HttpClient client, Api.ReadCodeFile request, HttpStatusCode status)
    {
        using var response = await client.PostAsJsonAsync("/api/v1/code/file", request, ApiJson.Options, Ct);
        Assert.True(response.StatusCode == status, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<Api.ApiFailure>(ApiJson.Options, Ct))!;
    }

    private static async Task<T> PostAsync<T>(HttpClient client, string path, object request)
    {
        using var response = await client.PostAsJsonAsync("/api/v1/" + path, request, ApiJson.Options, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<T>(ApiJson.Options, Ct))!;
    }
}
