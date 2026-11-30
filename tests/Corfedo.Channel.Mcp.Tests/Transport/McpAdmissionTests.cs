using Corfedo.Data.Entities.OAuth;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using static Corfedo.Channel.Mcp.Tests.Fixtures.McpHttp;

namespace Corfedo.Channel.Mcp.Tests.Transport;

[Trait("Category", "Integration")]
public sealed class McpAdmissionTests
{
    [Fact]
    public async Task Discovery_and_catalogue_are_bounded_public_contracts_and_every_request_needs_a_resource_token()
    {
        await using var f = await SearchWorld.FixtureAsync(TestOperations.Register, ReadEventsCapture.Capture());
        await using var world = await OAuthWorld.CreateAsync(f.Serving.Forge.Identity);
        var issuer = await IssuerAsync(world);
        var token = await AuthorizeAsync(world, issuer, world.Identity.Tenant);
        await world.RegisterClientAsync();
        var apiToken = await Flows.AuthorizeAsync(world, issuer, world.Identity.Tenant);
        var server = await McpTestServer.StartAsync(world, f, false);
        using var client = McpHttp.Client(server, token.AccessToken);
        using var metadata = await client.GetAsync("/.well-known/oauth-protected-resource/mcp", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, metadata.StatusCode);
        using var document = JsonDocument.Parse(await metadata.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(OAuthWorld.McpUri.AbsoluteUri, document.RootElement.GetProperty("resource").GetString());
        Assert.Equal(OAuthWorld.IssuerUri.AbsoluteUri, document.RootElement.GetProperty("authorization_servers")[0].GetString());
        Assert.Equal(["corfedo:repositories:code:read", "corfedo:repositories:dependencies:read", "corfedo:ai:invoke",
            "corfedo:repositories:security:read"], document.RootElement.GetProperty("scopes_supported").EnumerateArray().Select(x => x.GetString()));
        // The masked-credential sentence reaches the client once, in the server's instructions, not in each tool's description.
        var discovered = await McpHttp.ResultAsync(await McpHttp.SendAsync(client, "server/discover", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains(Corfedo.Tools.ToolCatalog.MaskedCredentials, discovered.GetProperty("instructions").GetString());
        var tools = await McpHttp.ResultAsync(await McpHttp.SendAsync(client, "tools/list", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(["find_usages", "list_repositories", "list_tree", "read_file", "search_code"], tools.GetProperty("tools").EnumerateArray().Select(x => x.GetProperty("name").GetString()).Order());
        foreach (var tool in tools.GetProperty("tools").EnumerateArray())
        {
            Assert.True(tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
            Assert.False(tool.TryGetProperty("outputSchema", out _));
            Assert.DoesNotContain("authority", tool.GetProperty("inputSchema").ToString(), StringComparison.OrdinalIgnoreCase);
        }
        foreach (var access in new string?[] { null, "upstream-token", apiToken.AccessToken, token.AccessToken + "x" })
        {
            using var invalid = McpHttp.Client(server, access);
            invalid.DefaultRequestHeaders.Add("Mcp-Session-Id", token.Connection.ToString());
            invalid.DefaultRequestHeaders.Add("Cookie", "corfedo=browser-ticket");
            using var response = await McpHttp.SendAsync(invalid, "tools/list", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("Bearer resource_metadata=\"" + OAuthWorld.IssuerUri.AbsoluteUri + ".well-known/oauth-protected-resource/mcp\", "
                + "scope=\"corfedo:repositories:code:read corfedo:repositories:dependencies:read corfedo:ai:invoke corfedo:repositories:security:read\"" + (access is null ? "" : ", error=\"invalid_token\""),
                response.Headers.WwwAuthenticate.ToString());
            Assert.True(response.Headers.CacheControl!.NoStore);
            Assert.Equal("unauthenticated", JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement.GetProperty("error").GetString());
        }
        using var legacy = await client.GetAsync("/mcp/sse", TestContext.Current.CancellationToken); Assert.Equal(HttpStatusCode.NotFound, legacy.StatusCode);
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Delete })
        {
            using var unsupported = await client.SendAsync(new HttpRequestMessage(method, "/mcp"), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, unsupported.StatusCode);
            Assert.Equal(["POST"], unsupported.Content.Headers.Allow);
        }
        Assert.Equal("invalid_argument", McpHttp.Failure(await McpHttp.CallAsync(client, "list_repositories", new { tenant_id = Guid.NewGuid() })).Code);
        var nested = await McpHttp.CallAsync(client, "search_code", new { request = new { query = new { kind = "text", text = "needle" }, history = true } });
        Assert.Equal("invalid_argument", McpHttp.Failure(nested).Code);
        client.DefaultRequestHeaders.Add("Origin", "https://attacker.test");
        using var origin = await McpHttp.SendAsync(client, "tools/list", cancellationToken: TestContext.Current.CancellationToken); Assert.Equal(HttpStatusCode.Forbidden, origin.StatusCode);
        Assert.Equal("invalid_origin", JsonDocument.Parse(await origin.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement.GetProperty("error").GetString());
        // A workspace policy that no longer selects the client denies admission once the resource server's change feed applies it.
        await world.SetClientPolicyAsync(world.Identity.Tenant, policy => { policy.McpClients = McpClientMode.Selected; policy.SelectedMcpClients = ["claude-code"]; });
        await server.WaitForFeedAsync();
        using var deselectedClient = McpHttp.Client(server, token.AccessToken);
        using var deselected = await McpHttp.SendAsync(deselectedClient, "tools/list", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, deselected.StatusCode);
        Assert.Equal("permission_denied", JsonDocument.Parse(await deselected.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement.GetProperty("error").GetString());
    }
}
