using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using ModelContextProtocol.Client;

namespace Corfedo.Channel.Mcp.Tests.Fixtures;

internal sealed class McpSdkSession : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Arguments = new(McpJson.Options)
    { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never,
      TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };
    private readonly WireReplies _wire;
    private readonly HttpClient _http;
    private HttpClientTransport? _transport;
    private McpClient? _client;

    private McpSdkSession(ApiServer server, string token)
    {
        _wire = new();
        _http = new(_wire) { BaseAddress = server.Address };
        _http.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        _http.DefaultRequestHeaders.Host = OAuthWorld.McpUri.Host;
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public static async Task<McpSdkSession> CreateAsync(ApiServer server, string token)
    {
        var session = new McpSdkSession(server, token);
        try
        {
            session._transport = new(new HttpClientTransportOptions
            { Endpoint = new(server.Address, "/mcp"), TransportMode = HttpTransportMode.StreamableHttp, EnableStandaloneGetStream = false }, session._http);
            session._client = await McpClient.CreateAsync(session._transport, new()
            { ProtocolVersion = "2026-07-28", ClientInfo = new() { Name = "qualified-client", Version = "1.0" } });
            return session;
        }
        catch { await session.DisposeAsync(); throw; }
    }

    public async Task<JsonElement> CallAsync(string name, object? arguments = null) => (await CallWithReplyAsync(name, arguments)).Result;

    /// <summary>
    /// Calls the tool through the SDK client and returns the validated result with the reply as the server sent it: the progress token of the
    /// request, null without <paramref name="progress"/>, and every JSON-RPC message of its SSE reply in order.
    /// </summary>
    public async Task<SdkCall> CallWithReplyAsync(string name, object? arguments = null, IProgress<ModelContextProtocol.ProgressNotificationValue>? progress = null)
    {
        var args = JsonSerializer.SerializeToElement(arguments ?? new { }, Arguments).EnumerateObject()
            .ToDictionary(item => item.Name, item => (object?)item.Value.Clone());
        var decoded = await _client!.CallToolAsync(name, args, progress);
        Assert.True(_wire.Calls.TryDequeue(out var call), "The SDK tool call must produce a captured HTTP reply.");
        Assert.Equal(decoded.IsError == true, call.Result.TryGetProperty("isError", out var error) && error.GetBoolean());
        Assert.Null(decoded.StructuredContent);
        return call with { Result = McpHttp.ValidateCall(name, call.Result) };
    }

    public async ValueTask DisposeAsync()
    {
        try { if (_client is not null) await _client.DisposeAsync(); }
        finally
        {
            try { if (_transport is not null) await _transport.DisposeAsync(); }
            finally { _http.Dispose(); }
        }
    }

    private sealed class WireReplies : DelegatingHandler
    {
        public WireReplies() : base(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = true, CookieContainer = new CookieContainer() }) { }
        public ConcurrentQueue<SdkCall> Calls { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var toolCall = false;
            string? token = null;
            if (request.Content is not null)
            {
                using var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
                toolCall = body.RootElement.TryGetProperty("method", out var method) && method.GetString() == "tools/call";
                if (toolCall && body.RootElement.GetProperty("params").TryGetProperty("_meta", out var meta)
                    && meta.TryGetProperty("progressToken", out var progressToken)) token = progressToken.ToString();
            }
            var response = await base.SendAsync(request, cancellationToken);
            if (toolCall)
            {
                var text = await response.Content.ReadAsStringAsync(cancellationToken);
                using var copy = new HttpResponseMessage(response.StatusCode) { Content = new StringContent(text) };
                foreach (var header in response.Headers) copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
                copy.Content.Headers.Clear();
                foreach (var header in response.Content.Headers) copy.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                Calls.Enqueue(new(await McpHttp.ResultAsync(copy), token, McpHttp.Messages(text)));
            }
            return response;
        }
    }
}

/// <summary>A tool call's validated result, the progress token its request carried and the messages of its reply in the order sent.</summary>
internal sealed record SdkCall(JsonElement Result, string? ProgressToken, JsonElement[] Messages);
