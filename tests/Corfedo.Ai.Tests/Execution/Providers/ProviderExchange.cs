using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Corfedo.Ai.Tests.Execution.Providers;

/// <summary>
/// An HTTP handler standing in for a provider: it records every request with its body and answers from a script of responses, in
/// order. Responses are canned server-sent event streams or error statuses.
/// </summary>
internal sealed class ProviderExchange : HttpMessageHandler
{
    private readonly Queue<Func<HttpResponseMessage>> responses = new();
    private readonly List<Recorded> requests = [];
    private readonly Lock gate = new();

    public sealed record Recorded
    {
        public required string Host { get; init; }
        public required string Path { get; init; }
        public required string Body { get; init; }
        public required IReadOnlyDictionary<string, string> Headers { get; init; }
        public JsonNode Json => JsonNode.Parse(Body)!;
    }

    public IReadOnlyList<Recorded> Requests { get { lock (gate) return [.. requests]; } }

    /// <summary>Answers the next request with these server-sent events, each a (type, JSON data) pair; a null type sends data only.</summary>
    public ProviderExchange Events(params (string? Type, object Data)[] events)
    {
        var text = new StringBuilder();
        foreach (var (type, data) in events)
        {
            if (type is not null) text.Append("event: ").Append(type).Append('\n');
            text.Append("data: ").Append(data as string ?? JsonSerializer.Serialize(data)).Append("\n\n");
        }
        return Add(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(text.ToString(), Encoding.UTF8, "text/event-stream")
        });
    }

    /// <summary>Answers the next <paramref name="count"/> requests with an error status that permits an immediate retry.</summary>
    public ProviderExchange Status(HttpStatusCode status, int count = 1, string body = """{"error":{"type":"error","message":"scripted"}}""")
    {
        for (var index = 0; index < count; index++)
            Add(() =>
            {
                var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                response.Headers.TryAddWithoutValidation("retry-after-ms", "0");
                response.Headers.TryAddWithoutValidation("Retry-After", "0");
                return response;
            });
        return this;
    }

    /// <summary>Answers the next request with this JSON body, as an identity service's token endpoint would.</summary>
    public ProviderExchange Json(string body) =>
        Add(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

    /// <summary>Fails the next <paramref name="count"/> requests with the exception, as a broken connection or a timeout would.</summary>
    public ProviderExchange Throw(Func<Exception> error, int count = 1)
    {
        for (var index = 0; index < count; index++) Add(() => throw error());
        return this;
    }

    private ProviderExchange Add(Func<HttpResponseMessage> response)
    {
        lock (gate) responses.Enqueue(response);
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        Func<HttpResponseMessage> next;
        lock (gate)
        {
            requests.Add(new()
            {
                Host = request.RequestUri!.Authority, Path = request.RequestUri.AbsolutePath, Body = body,
                Headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
                    .ToDictionary(x => x.Key.ToLowerInvariant(), x => string.Join(",", x.Value))
            });
            next = responses.Count > 0 ? responses.Dequeue() : throw new InvalidOperationException("The provider script has no further response.");
        }
        var response = next();
        response.RequestMessage = request;
        return response;
    }
}
