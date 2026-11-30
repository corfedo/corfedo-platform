using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Corfedo.Ai.Execution.Providers.Anthropic;

/// <summary>
/// Anthropic Messages requests in Google Vertex AI's shape, sent over the authenticated provider HTTP client below the SDK, whose own cloud
/// adapter hook is internal. The SDK posts <c>{base}/v1/messages</c> with the model in the body; Vertex AI takes
/// <c>{base}/models/{model}:streamRawPredict</c> (<c>:rawPredict</c> without streaming) and the API version in the body instead of the
/// <c>anthropic-version</c> header. Other Anthropic endpoints fail before they are sent.
/// </summary>
internal sealed class VertexRawPredict(HttpClient inner) : HttpMessageHandler
{
    public const string Version = "vertex-2023-10-16";
    private const string Messages = "/v1/messages";

    public static HttpClient Client(HttpClient inner) => new(new VertexRawPredict(inner), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri ?? throw new InvalidOperationException("A provider request has an absolute URI.");
        if (request.Method != HttpMethod.Post || !uri.AbsolutePath.EndsWith(Messages, StringComparison.Ordinal) || request.Content is null)
            throw new NotSupportedException($"Vertex AI serves Anthropic Messages only, not {request.Method} {uri.AbsolutePath}.");
        var body = JsonNode.Parse(await request.Content.ReadAsByteArrayAsync(cancellationToken)) as JsonObject
            ?? throw new InvalidOperationException("An Anthropic Messages request has a JSON object body.");
        if (body["model"] is not JsonValue value || value.GetValueKind() != JsonValueKind.String || value.GetValue<string>() is not { Length: > 0 } model)
            throw new InvalidOperationException("An Anthropic Messages request names its model.");
        body.Remove("model");
        body["anthropic_version"] = Version;
        var streaming = body["stream"]?.GetValueKind() == JsonValueKind.True;
        // "@" separates a Vertex AI model's version, and a path segment may contain it.
        var path = $"{uri.AbsolutePath[..^Messages.Length]}/models/{Uri.EscapeDataString(model).Replace("%40", "@", StringComparison.Ordinal)}";
        // The SDK's client marks its request as sent, so the provider client sends a copy.
        var adapted = new HttpRequestMessage(HttpMethod.Post, new UriBuilder(uri) { Path = path + (streaming ? ":streamRawPredict" : ":rawPredict"), Query = "" }.Uri)
        {
            Version = request.Version, VersionPolicy = request.VersionPolicy,
            Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body)) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } }
        };
        foreach (var header in request.Headers.Where(x => !x.Key.Equals("anthropic-version", StringComparison.OrdinalIgnoreCase)))
            adapted.Headers.TryAddWithoutValidation(header.Key, header.Value);
        foreach (var option in request.Options) ((IDictionary<string, object?>)adapted.Options)[option.Key] = option.Value;
        return await inner.SendAsync(adapted, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }
}
