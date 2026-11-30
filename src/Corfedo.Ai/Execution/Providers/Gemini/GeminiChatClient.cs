using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Corfedo.Ai.Providers.Connectivity;
using Microsoft.Extensions.AI;

namespace Corfedo.Ai.Execution.Providers.Gemini;

/// <summary>
/// The Gemini <c>generateContent</c> API as a chat client, streamed with <c>streamGenerateContent?alt=sse</c> under a base URL that ends before
/// <c>/models</c> (the Gemini API's <c>/v1beta</c>, or a Vertex AI publisher path). The HTTP client authenticates.
/// </summary>
/// <remarks>
/// A thought signature arrives on the text or function call part it belongs to and becomes a <see cref="TextReasoningContent"/> whose
/// protected data is the signature, right after that part's content; in a request, such a content is put back on the part before it, or on an
/// empty text part when nothing precedes it in the message. Function results are sent with the name of the call they answer. Requests that
/// fail with 408, 409, 429 or a server error, or whose connection fails before a response, are sent again up to
/// <see cref="ProviderModelClients.Retries"/> times with backoff, honouring Retry-After and Google's RetryInfo.
/// </remarks>
internal sealed class GeminiChatClient(HttpClient http, string endpoint, string model) : IChatClient
{
    // The time to the response headers of one attempt, as for the SDK clients.
    private static readonly TimeSpan NetworkTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromSeconds(60);
    private const int MaximumErrorBytes = 64 << 10;

    private readonly Uri _streamUri = new($"{endpoint.TrimEnd('/')}/models/{Uri.EscapeDataString(model)}:streamGenerateContent?alt=sse");

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        await GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(Request(messages, options));
        using var response = await SendAsync(body, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var calls = 0;
        await foreach (var item in SseParser.Create(stream).EnumerateAsync(cancellationToken))
        {
            using var chunk = JsonDocument.Parse(item.Data);
            yield return Update(chunk.RootElement, ref calls);
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() { }

    private async Task<HttpResponseMessage> SendAsync(byte[] body, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _streamUri) { Content = new ByteArrayContent(body) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            HttpResponseMessage response;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(NetworkTimeout);
                try { response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token); }
                catch (Exception error) when (attempt < ProviderModelClients.Retries && !cancellationToken.IsCancellationRequested && Retryable(error))
                {
                    await Task.Delay(Backoff(attempt, null), cancellationToken);
                    continue;
                }
            }
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                var content = await ErrorBodyAsync(response, cancellationToken);
                var status = (int)response.StatusCode;
                if (attempt < ProviderModelClients.Retries && status is 408 or 409 or 429 or >= 500)
                {
                    await Task.Delay(Backoff(attempt, RetryAfter(response) ?? GoogleErrors.RetryDelay(content)), cancellationToken);
                    continue;
                }
                throw new GeminiApiException(status, GoogleErrors.Reason(content));
            }
        }
    }

    // A connection that failed or timed out before a response; a blocked endpoint or rejected credential fails at once.
    private static bool Retryable(Exception error) => error switch
    {
        HttpRequestException { InnerException: ProviderEndpointBlockedException } => false,
        HttpRequestException or IOException or OperationCanceledException => true,
        _ => false
    };

    // Exponential from half a second to eight with jitter, or the server's delay up to a minute.
    private static TimeSpan Backoff(int attempt, TimeSpan? server) => server is { } delay ? delay < MaximumRetryDelay ? delay : MaximumRetryDelay
        : TimeSpan.FromSeconds(Math.Min(0.5 * Math.Pow(2, attempt), 8) * (0.75 + Random.Shared.NextDouble() * 0.25));

    private static TimeSpan? RetryAfter(HttpResponseMessage response) => response.Headers.RetryAfter switch
    {
        { Delta: { } delta } => delta,
        { Date: { } date } => date - DateTimeOffset.UtcNow is { Ticks: > 0 } wait ? wait : TimeSpan.Zero,
        _ => null
    };

    private static async Task<byte[]> ErrorBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[MaximumErrorBytes];
        var length = 0;
        int read;
        while (length < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken)) > 0) length += read;
        return buffer[..length];
    }

    private static JsonObject Request(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var system = new JsonArray();
        var contents = new JsonArray();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.System)
            {
                foreach (var text in message.Contents.OfType<TextContent>().Where(x => x.Text.Length > 0)) system.Add(new JsonObject { ["text"] = text.Text });
                continue;
            }
            var role = message.Role == ChatRole.Assistant ? "model" : "user";
            var parts = new JsonArray();
            foreach (var content in message.Contents)
                switch (content)
                {
                    case TextContent { Text.Length: > 0 } text:
                        parts.Add(new JsonObject { ["text"] = text.Text });
                        break;
                    case FunctionCallContent call:
                        names[call.CallId] = call.Name;
                        parts.Add(new JsonObject
                        {
                            ["functionCall"] = new JsonObject
                            {
                                ["id"] = call.CallId, ["name"] = call.Name, ["args"] = JsonSerializer.SerializeToNode(call.Arguments ?? new Dictionary<string, object?>())
                            }
                        });
                        break;
                    case FunctionResultContent result:
                        parts.Add(new JsonObject
                        {
                            ["functionResponse"] = new JsonObject
                            {
                                ["id"] = result.CallId,
                                ["name"] = names.TryGetValue(result.CallId, out var name) ? name
                                    : throw new InvalidOperationException("A function result answers no function call of the request."),
                                ["response"] = new JsonObject { ["output"] = JsonSerializer.SerializeToNode(result.Result) }
                            }
                        });
                        break;
                    case TextReasoningContent { ProtectedData.Length: > 0 } signature:
                        if (parts.Count > 0 && parts[^1] is JsonObject signed && !signed.ContainsKey("thoughtSignature"))
                            signed["thoughtSignature"] = signature.ProtectedData;
                        else parts.Add(new JsonObject { ["text"] = "", ["thoughtSignature"] = signature.ProtectedData });
                        break;
                }
            if (parts.Count == 0) continue;
            // Consecutive messages of one role, such as function results followed by a note, form one content.
            if (contents.Count > 0 && contents[^1] is JsonObject previous && (string?)previous["role"] == role)
                foreach (var part in parts.ToArray())
                {
                    parts.Remove(part);
                    previous["parts"]!.AsArray().Add(part);
                }
            else contents.Add(new JsonObject { ["role"] = role, ["parts"] = parts });
        }

        var request = new JsonObject { ["contents"] = contents };
        if (system.Count > 0) request["systemInstruction"] = new JsonObject { ["parts"] = system };
        var declarations = new JsonArray();
        foreach (var tool in options?.Tools?.OfType<AIFunctionDeclaration>() ?? [])
            declarations.Add(new JsonObject
            {
                ["name"] = tool.Name, ["description"] = tool.Description, ["parametersJsonSchema"] = JsonNode.Parse(tool.JsonSchema.GetRawText())
            });
        if (declarations.Count > 0)
        {
            request["tools"] = new JsonArray(new JsonObject { ["functionDeclarations"] = declarations });
            request["toolConfig"] = new JsonObject
            {
                ["functionCallingConfig"] = new JsonObject
                {
                    ["mode"] = options!.ToolMode switch { NoneChatToolMode => "NONE", RequiredChatToolMode => "ANY", _ => "AUTO" }
                }
            };
        }
        var generation = new JsonObject();
        if (options?.MaxOutputTokens is { } maximum) generation["maxOutputTokens"] = maximum;
        if (options?.ResponseFormat is ChatResponseFormatJson json)
        {
            generation["responseMimeType"] = "application/json";
            if (json.Schema is { } schema) generation["responseJsonSchema"] = JsonNode.Parse(schema.GetRawText());
        }
        if (generation.Count > 0) request["generationConfig"] = generation;
        return request;
    }

    // One streamed GenerateContentResponse: the first candidate's parts, its finish reason and the usage so far.
    private static ChatResponseUpdate Update(JsonElement chunk, ref int calls)
    {
        var update = new ChatResponseUpdate { Role = ChatRole.Assistant, ModelId = String(chunk, "modelVersion"), ResponseId = String(chunk, "responseId") };
        if (chunk.TryGetProperty("candidates", out var candidates) && candidates.ValueKind == JsonValueKind.Array && candidates.GetArrayLength() > 0)
        {
            var candidate = candidates[0];
            if (candidate.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Object
                && content.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
                foreach (var part in parts.EnumerateArray())
                {
                    // Thought summaries are only sent when requested; their signatures are not needed without them.
                    if (part.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True) continue;
                    if (String(part, "text") is { Length: > 0 } text) update.Contents.Add(new TextContent(text));
                    else if (part.TryGetProperty("functionCall", out var call) && call.ValueKind == JsonValueKind.Object && String(call, "name") is { } name)
                    {
                        calls++;
                        var arguments = call.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Object
                            ? args.Deserialize<Dictionary<string, object?>>() : [];
                        update.Contents.Add(new FunctionCallContent(String(call, "id") ?? $"call_{calls}", name, arguments));
                    }
                    if (String(part, "thoughtSignature") is { Length: > 0 } signature) update.Contents.Add(new TextReasoningContent(null) { ProtectedData = signature });
                }
            if (String(candidate, "finishReason") is { } finish)
            {
                if (finish is "MALFORMED_FUNCTION_CALL" or "UNEXPECTED_TOOL_CALL" or "TOO_MANY_TOOL_CALLS")
                    update.Contents.Add(new ErrorContent("The model ended its response with an invalid function call.") { ErrorCode = finish });
                update.FinishReason = finish switch
                {
                    "MAX_TOKENS" => ChatFinishReason.Length,
                    "SAFETY" or "RECITATION" or "LANGUAGE" or "BLOCKLIST" or "PROHIBITED_CONTENT" or "SPII" or "IMAGE_SAFETY"
                        or "IMAGE_PROHIBITED_CONTENT" or "IMAGE_RECITATION" => ChatFinishReason.ContentFilter,
                    _ => ChatFinishReason.Stop
                };
            }
        }
        else if (chunk.TryGetProperty("promptFeedback", out var feedback) && feedback.ValueKind == JsonValueKind.Object && String(feedback, "blockReason") is not null)
            update.FinishReason = ChatFinishReason.ContentFilter;
        if (chunk.TryGetProperty("usageMetadata", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            // The prompt count includes cached tokens, and thoughts are output beside the candidates.
            var thoughts = Count(usage, "thoughtsTokenCount");
            update.Contents.Add(new UsageContent(new UsageDetails
            {
                InputTokenCount = Count(usage, "promptTokenCount"), OutputTokenCount = Count(usage, "candidatesTokenCount") + (thoughts ?? 0),
                TotalTokenCount = Count(usage, "totalTokenCount"), CachedInputTokenCount = Count(usage, "cachedContentTokenCount"),
                ReasoningTokenCount = thoughts
            }));
        }
        return update;
    }

    private static string? String(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Count(JsonElement usage, string name) =>
        usage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var count) ? count : null;
}

/// <summary>A Gemini API error response: its HTTP status and the ErrorInfo reason, such as <c>API_KEY_INVALID</c>.</summary>
internal sealed class GeminiApiException(int status, string? reason)
    : Exception($"The Gemini API answered {status}{(reason is null ? "" : " " + reason)}.")
{
    public int Status { get; } = status;
    public string? Reason { get; } = reason;
}
