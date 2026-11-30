using static Corfedo.Channel.Mcp.Tests.Fixtures.McpHttp;
using static Corfedo.Channel.Mcp.Tests.Fixtures.McpText;
using System.Net;
using Corfedo.Testing.Postgres;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Mcp.Tests.Tools;

[Trait("Category", "Integration")]
public sealed class McpReadToolTests(Xunit.ITestOutputHelper output)
{
    private static object Search(string? continuation = null) => new { query = "\"needle\"", limit = 1, continuation };
    private static object FileArgs(string page) => new { repository = Headers(page)[0].Repository, path = Paths(page)[0] };

    [Fact]
    public async Task Read_tools_preserve_independent_tenants_refresh_continuations_and_warm_gateway()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        f.First.OnReadFile = f.Second.OnReadFile = (request, _) => Task.FromResult(EngineReadResponses.Found(request));
        await using var world = await OAuthWorld.CreateAsync(f.Serving.Forge.Identity);
        var issuer = await IssuerAsync(world);
        var a = await AuthorizeAsync(world, issuer, world.Identity.Tenant);
        var other = await AuthorizeAsync(world, issuer, world.Identity.Tenant);
        var b = await AuthorizeAsync(world, issuer, world.Identity.OtherTenant);
        var ingress = new DatabaseCommandCapture();
        var server = await McpTestServer.StartAsync(world, f, true, ingress);
        using var ca = McpHttp.Client(server, a.AccessToken);
        using var co = McpHttp.Client(server, other.AccessToken);
        using var cb = McpHttp.Client(server, b.AccessToken, OAuthWorld.OtherIssuerUri);
        Assert.Single(Names(McpHttp.Text(await McpHttp.CallAsync(ca, "list_repositories"))));
        Assert.Equal("no repositories\n", McpHttp.Text(await McpHttp.CallAsync(cb, "list_repositories")));
        await SearchWorld.WarmAsync(f);
        await McpHttp.CallAsync(ca, "search_code", Search());
        ingress.Reset(); f.Commands.Reset();
        var page = McpHttp.Text(await McpHttp.CallAsync(ca, "search_code", Search()));
        Assert.Single(Paths(page)); Assert.NotNull(Continuation(page));
        Assert.Empty(ingress.Commands); SearchWorld.AssertWarm(f);
        output.WriteLine($"MCP warm search (gRPC): ingress SQL={ingress.Commands.Count}, Gateway SQL={f.Commands.Commands.Count}, transactions={f.Commands.TransactionStarts}");
        // A continuation belongs to its connection.
        Assert.Equal("invalid_argument", McpHttp.Failure(await McpHttp.CallAsync(co, "search_code", Search(Continuation(page)))).Code);
        // Another tenant's repository is indistinguishable from an unknown one.
        Assert.Equal("repository_not_found", McpHttp.Failure(await McpHttp.CallAsync(cb, "read_file", FileArgs(page))).Code);
        Assert.Equal("0123456789ab\n", Source(McpHttp.Text(await McpHttp.CallAsync(co, "read_file", FileArgs(page)))));
        await using (var db = world.Identity.SystemDb())
            await db.AuthenticationSessions.Where(x => x.ActorId == world.Identity.Actor).ExecuteUpdateAsync(update => update.SetProperty(x => x.RevokedAt, DateTimeOffset.UtcNow), cancellationToken: TestContext.Current.CancellationToken);
        using var tokenClient = issuer.Client();
        var refreshed = await OAuthClient.RefreshAsync(tokenClient, a.RefreshToken, OAuthWorld.ClientId("mcp-native"));
        Assert.True(refreshed.Succeeded, refreshed.Error);
        ca.DefaultRequestHeaders.Authorization = new("Bearer", refreshed.AccessToken);
        Assert.Single(Names(McpHttp.Text(await McpHttp.CallAsync(ca, "list_repositories"))));
        ingress.Reset(); f.Commands.Reset();
        var next = McpHttp.Text(await McpHttp.CallAsync(ca, "search_code", Search(Continuation(page))));
        Assert.Single(Paths(next)); Assert.NotEqual(Continuation(page), Continuation(next));
        Assert.Contains(f.First.Requests.Concat(f.Second.Requests), x => !x.After.IsEmpty);
        SearchWorld.AssertWarm(f);
        output.WriteLine($"MCP continuation (gRPC): ingress SQL={ingress.Commands.Count}, Gateway SQL={f.Commands.Commands.Count}, transactions={f.Commands.TransactionStarts}");
        await world.RevokeConnectionAsync(a.Connection);
        await server.WaitForFeedAsync();
        using var revoked = await McpHttp.SendAsync(ca, "tools/list", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
        Assert.Contains("invalid_token", revoked.Headers.WwwAuthenticate.ToString());
        // The other connections stay admitted.
        Assert.Single(Names(McpHttp.Text(await McpHttp.CallAsync(co, "list_repositories"))));
        Assert.Equal("no repositories\n", McpHttp.Text(await McpHttp.CallAsync(cb, "list_repositories")));
    }

}
