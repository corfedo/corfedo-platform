using System.Net;
using System.Text;
using Corfedo.Features.Search.Reads;
using Corfedo.Testing.Processes;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Mcp.Tests.Transport;

[Trait("Category", "Integration")]
public sealed class McpFailureTests
{
    private static object Query() => new { query = "\"needle\"", limit = 1 };

    [Fact]
    public async Task A_connection_without_code_read_is_denied_before_code_dispatch_and_bodies_are_bounded()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        await using var world = await OAuthWorld.CreateAsync(f.Serving.Forge.Identity);
        await world.RegisterClientAsync("mcp-native");
        var issuer = await world.StartIssuerAsync();
        var token = await Flows.AuthorizeAsync(world, issuer, world.Identity.Tenant, resource: OAuthWorld.McpUri.AbsoluteUri,
            clientId: OAuthWorld.ClientId("mcp-native"), scope: "corfedo:ai:invoke offline_access");
        var server = await McpTestServer.StartAsync(world, f, true);
        using var client = McpHttp.Client(server, token.AccessToken);
        // The tools read repositories: a connection without repository permissions is offered none and cannot search.
        var tools = await McpHttp.ResultAsync(await McpHttp.SendAsync(client, "tools/list", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(tools.GetProperty("tools").EnumerateArray());
        Assert.Equal("permission_denied", McpHttp.Failure(await McpHttp.CallAsync(client, "search_code", Query())).Code);
        Assert.Empty(f.First.Requests); Assert.Empty(f.Second.Requests);
        using var oversized = await client.PostAsync("/mcp", new StringContent(new string(' ', 256 * 1024 + 1), Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
        Assert.True(oversized.Headers.CacheControl!.NoStore);
        Assert.Empty(f.First.Requests); Assert.Empty(f.Second.Requests);
    }

    // Dependency tools need the dependencies scope and security tools the opt-in security scope, each with repository metadata.
    [Fact]
    public async Task Dependency_and_security_tools_follow_the_connection_scopes()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        await using var world = await OAuthWorld.CreateAsync(f.Serving.Forge.Identity);
        await world.RegisterClientAsync("mcp-native");
        var issuer = await world.StartIssuerAsync();
        Task<string> Token(string scope) => Flows.AuthorizeAsync(world, issuer, world.Identity.Tenant, resource: OAuthWorld.McpUri.AbsoluteUri,
            clientId: OAuthWorld.ClientId("mcp-native"), scope: scope + " offline_access").ContinueWith(x => x.Result.AccessToken, TaskScheduler.Default);
        var server = await McpTestServer.StartAsync(world, f, false);
        async Task<string?[]> Tools(HttpClient client) => [.. (await McpHttp.ResultAsync(await McpHttp.SendAsync(client, "tools/list",
            cancellationToken: TestContext.Current.CancellationToken))).GetProperty("tools").EnumerateArray().Select(x => x.GetProperty("name").GetString())];

        using var code = McpHttp.Client(server, await Token("corfedo:repositories:code:read"));
        Assert.Equal(["list_repositories", "search_code", "find_usages", "read_file", "list_tree"], await Tools(code));
        Assert.Equal("permission_denied", McpHttp.Failure(await McpHttp.CallAsync(code, "list_dependencies", new { repository = "x" })).Code);

        // Both scopes include repository details, so they serve their tools without another scope.
        using var reads = McpHttp.Client(server, await Token("corfedo:repositories:dependencies:read corfedo:repositories:security:read"));
        Assert.Equal(["list_repositories", "list_dependencies", "find_package", "list_security_findings", "get_security_finding", "list_advisories",
            "get_advisory"], await Tools(reads));
        var name = await f.RepositoryNameAsync();
        Assert.StartsWith($"## {name}", McpHttp.Text(await McpHttp.CallAsync(reads, "list_dependencies", new { repository = name })));
        Assert.Equal("security: 1 pending\nno findings\n", McpHttp.Text(await McpHttp.CallAsync(reads, "list_security_findings", new { severities = new[] { "critical" } })));
        Assert.Equal("invalid_argument", McpHttp.Failure(await McpHttp.CallAsync(reads, "list_security_findings", new { package = "lodash" })).Code);
        Assert.Equal("repository_not_found", McpHttp.Failure(await McpHttp.CallAsync(reads, "get_security_finding", new { repository = "missing", finding = 1 })).Code);
    }

    [Fact]
    public async Task Connections_share_actor_capacity_and_cancellation_recovers_capacity()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture(), limits: new ReadExecutionOptions
            { Deadline = TimeSpan.FromSeconds(1), ActiveRequests = 1, ActivePerTenant = 1, ActivePerActor = 1, QueuedRequests = 0, QueuedPerTenant = 0, QueuedPerActor = 0 });
        await using var world = await OAuthWorld.CreateAsync(f.Serving.Forge.Identity);
        await world.RegisterClientAsync("mcp-native");
        var issuer = await world.StartIssuerAsync();
        var first = await Flows.AuthorizeAsync(world, issuer, world.Identity.Tenant, resource: OAuthWorld.McpUri.AbsoluteUri, clientId: OAuthWorld.ClientId("mcp-native"));
        var second = await Flows.AuthorizeAsync(world, issuer, world.Identity.Tenant, resource: OAuthWorld.McpUri.AbsoluteUri, clientId: OAuthWorld.ClientId("mcp-native"));
        var server = await McpTestServer.StartAsync(world, f, true);
        using var client = McpHttp.Client(server, first.AccessToken);
        using var other = McpHttp.Client(server, second.AccessToken);
        var normal = f.First.OnCall!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.First.OnCall = f.Second.OnCall = async (_, context) =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, context.CancellationToken); }
            finally { observed.TrySetResult(); }
            throw new InvalidOperationException("The engine request must be cancelled.");
        };
        using var cancelled = new CancellationTokenSource();
        var held = McpHttp.SendAsync(client, "tools/call", McpHttp.Parameters("search_code", Query()), cancelled.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            var failure = McpHttp.Failure(await McpHttp.CallAsync(other, "search_code", Query()));
            Assert.Equal(("resource_exhausted", (int?)1), (failure.Code, failure.RetryAfterSeconds));
        }
        finally
        {
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => held);
            await observed.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        }
        f.First.OnCall = f.Second.OnCall = normal;
        await Eventual.UntilAsync(async () =>
        {
            var result = await McpHttp.CallAsync(other, "search_code", Query());
            return !result.TryGetProperty("isError", out var error) || !error.GetBoolean();
        }, "MCP capacity recovery after cancellation");
        f.First.OnCall = f.Second.OnCall = async (request, context) =>
        { await Task.Delay(1500, context.CancellationToken); return await normal(request, context); };
        Assert.Equal("deadline_exceeded", McpHttp.Failure(await McpHttp.CallAsync(client, "search_code", Query())).Code);
    }
}
