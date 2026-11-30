using Corfedo.Contracts.Authorization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;

namespace Corfedo.Channel.Mcp.Tests.Fixtures;

internal static class McpHttp
{
    /// <summary>An MCP client of a workspace host (tenant-a by default).</summary>
    public static HttpClient Client(ApiServer server, string? access = null, Uri? origin = null)
    {
        var client = server.Client(host: (origin ?? OAuthWorld.IssuerUri).Host);
        if (access is not null) client.DefaultRequestHeaders.Authorization = new("Bearer", access);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        client.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");
        client.DefaultRequestHeaders.Add("MCP-Protocol-Version", "2026-07-28");
        return client;
    }

    private static readonly JsonSerializerOptions ArgumentJson = new(McpJson.Options)
    { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never,
      TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };

    public static JsonObject Parameters(string? name = null, object? arguments = null)
    {
        var parameters = new JsonObject
        {
            ["_meta"] = new JsonObject
            {
                [MetaKeys.ProtocolVersion] = "2026-07-28",
                [MetaKeys.ClientCapabilities] = new JsonObject(),
                [MetaKeys.ClientInfo] = new JsonObject { ["name"] = "qualified-client", ["version"] = "1.0" }
            }
        };
        if (name is not null)
        {
            parameters["name"] = name;
            parameters["arguments"] = JsonSerializer.SerializeToNode(arguments ?? new { }, ArgumentJson);
        }
        return parameters;
    }

    public static async Task<HttpResponseMessage> SendAsync(HttpClient client, string method, JsonObject? parameters = null,
        CancellationToken cancellationToken = default)
    {
        parameters ??= Parameters();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new JsonObject
                { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = parameters })
        };
        request.Headers.Add("Mcp-Method", method);
        if (parameters["name"] is { } name) request.Headers.Add("Mcp-Name", name.GetValue<string>());
        return await client.SendAsync(request, cancellationToken);
    }

    public static async Task<JsonElement> ResultAsync(HttpResponseMessage response)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, text);
            Assert.True(response.Headers.CacheControl!.NoStore);
            Assert.False(response.Headers.Contains("Mcp-Session-Id"));
            // Streamable HTTP uses a request-scoped SSE reply; there is no persistent /sse connection.
            Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
            var reply = Messages(text)[^1];
            Assert.False(reply.TryGetProperty("error", out _), reply.ToString());
            return reply.GetProperty("result").Clone();
        }
    }

    /// <summary>The JSON-RPC messages of a request-scoped SSE reply, in the order the server sent them.</summary>
    public static JsonElement[] Messages(string text) =>
        [.. text.Split('\n').Where(line => line.StartsWith("data: ")).Select(line => { using var d = JsonDocument.Parse(line[6..]); return d.RootElement.Clone(); })];

    public static async Task<JsonElement> CallAsync(HttpClient client, string name, object? arguments = null)
    {
        var result = await ResultAsync(await SendAsync(client, "tools/call", Parameters(name, arguments)));
        return ValidateCall(name, result);
    }

    public static JsonElement ValidateCall(string name, JsonElement result)
    {
        // Results and failures are text content only, never structured content.
        var text = Assert.Single(result.GetProperty("content").EnumerateArray()).GetProperty("text").GetString()!;
        Assert.False(result.TryGetProperty("structuredContent", out _), name);
        if (result.TryGetProperty("isError", out var error) && error.GetBoolean())
        {
            var failure = JsonSerializer.Deserialize<McpFailure>(text, McpJson.Options)!;
            Assert.False(string.IsNullOrWhiteSpace(failure.Message));
            Assert.True(Guid.TryParse(failure.CorrelationId, out _));
        }
        else Assert.EndsWith("\n", text);
        return result;
    }

    /// <summary>The text of a successful result.</summary>
    public static string Text(JsonElement result)
    {
        Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean(), result.ToString());
        return Assert.Single(result.GetProperty("content").EnumerateArray()).GetProperty("text").GetString()!;
    }

    /// <summary>The failure of an error result.</summary>
    public static McpFailure Failure(JsonElement result)
    {
        Assert.True(result.GetProperty("isError").GetBoolean(), result.ToString());
        return JsonSerializer.Deserialize<McpFailure>(Assert.Single(result.GetProperty("content").EnumerateArray()).GetProperty("text").GetString()!, McpJson.Options)!;
    }

    internal static async Task<IssuerServer> IssuerAsync(OAuthWorld world)
    {
        await world.RegisterClientAsync("mcp-native");
        return await world.StartIssuerAsync();
    }

    /// <summary>An MCP connection on the tenant's workspace host.</summary>
    internal static async Task<IssuedConnection> AuthorizeAsync(OAuthWorld world, IssuerServer issuer, Guid tenant,
        string scope = "corfedo:repositories:code:read offline_access", ResourceKindSelection? selection = null, Guid? actor = null) =>
        await Flows.AuthorizeAsync(world, issuer, tenant, actor: actor, resource: Corfedo.Contracts.Hosting.WorkspaceResources.Mcp(await world.OriginAsync(tenant)).AbsoluteUri,
            clientId: OAuthWorld.ClientId("mcp-native"), scope: scope, selection: selection);

}
