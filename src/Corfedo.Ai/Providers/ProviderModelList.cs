using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Corfedo.Ai.Providers.Catalog;
using Corfedo.Ai.Providers.Connectivity;
using AiRules = Corfedo.Contracts.Ai.AiRules;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Providers;

/// <summary>
/// The outcome of listing a provider's models: a failure, or the model IDs and whether the provider listed more than are kept. A service that
/// does not list its models has none and is not <see cref="Listed"/>.
/// </summary>
internal sealed record ProviderModelListing
{
    public AiProviderTestFailureKind? Failure { get; init; }
    public bool Listed { get; init; } = true;
    public required string[] Models { get; init; }
    public required bool Truncated { get; init; }

    public static ProviderModelListing Failed(AiProviderTestFailureKind failure) => new() { Failure = failure, Models = [], Truncated = false };
}

/// <summary>
/// Lists a provider's models through its model-list endpoint with a client that authenticates with the connection's credential: Anthropic's
/// paged <c>/v1/models</c>, <c>/models</c>, Amazon Bedrock's on-demand text foundation models and system inference profiles, or the Gemini
/// API's paged models that support <c>generateContent</c>. OpenRouter
/// lists models without a key, so its key is also read through <c>/key</c>. Microsoft Foundry's <c>/openai/v1/models</c> lists base models
/// rather than the deployments calls name, so it only checks the credential. Google Vertex AI lists no models a project may call, so listing the
/// project's endpoints in the location checks the credential and the project. No tokens are spent. Calls go through <see cref="ProviderHttp"/>,
/// whose egress checks apply to the addresses connected to.
/// </summary>
internal static class ProviderModelList
{
    public const int MaximumModels = 1000;
    private const int MaximumPages = 10, MaximumResponseBytes = 8 << 20;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    public static async Task<ProviderModelListing> ListAsync(HttpClient http, ProviderEgress egress, ModelListEndpoint listing,
        AiProviderProtocolKind protocol, string endpoint, CancellationToken cancellationToken)
    {
        if (egress.Rejection(new Uri(endpoint)) is not null) return ProviderModelListing.Failed(AiProviderTestFailureKind.Blocked);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            var models = new List<string>();
            var truncated = false;
            if (listing == ModelListEndpoint.AnthropicModels)
            {
                string? after = null;
                for (var page = 1; ; page++)
                {
                    var (failure, body) = await GetAsync(http, listing, endpoint,
                        "v1/models?limit=1000" + (after is null ? "" : "&after_id=" + Uri.EscapeDataString(after)), timeout.Token);
                    if (failure is not null) return ProviderModelListing.Failed(failure.Value);
                    using (body)
                    {
                        if (!Collect(body!.RootElement, models)) return ProviderModelListing.Failed(AiProviderTestFailureKind.UnexpectedResponse);
                        var more = body.RootElement.TryGetProperty("has_more", out var hasMore) && hasMore.ValueKind == JsonValueKind.True;
                        after = body.RootElement.TryGetProperty("last_id", out var last) && last.ValueKind == JsonValueKind.String
                            ? last.GetString()
                            : null;
                        if (!more || after is null) break;
                        if (page == MaximumPages || models.Count >= MaximumModels)
                        {
                            truncated = true;
                            break;
                        }
                    }
                }
            }
            else if (listing == ModelListEndpoint.BedrockModels)
            {
                // Bedrock serves Anthropic Messages for Claude models only, and the OpenAI protocols for the other providers' models.
                var anthropic = protocol == AiProviderProtocolKind.AnthropicMessages;
                var (failure, body) = await GetAsync(http, listing, endpoint, "foundation-models?byInferenceType=ON_DEMAND&byOutputModality=TEXT",
                    timeout.Token);
                if (failure is not null) return ProviderModelListing.Failed(failure.Value);
                using (body)
                {
                    if (!CollectFoundationModels(body!.RootElement, anthropic, models))
                        return ProviderModelListing.Failed(AiProviderTestFailureKind.UnexpectedResponse);
                }

                // System inference profiles, a page at a time.
                string? next = null;
                for (var page = 1; ; page++)
                {
                    (failure, body) = await GetAsync(http, listing, endpoint,
                        "inference-profiles?maxResults=1000&type=SYSTEM_DEFINED" + (next is null ? "" : "&nextToken=" + Uri.EscapeDataString(next)),
                        timeout.Token);
                    if (failure is not null) return ProviderModelListing.Failed(failure.Value);
                    using (body)
                    {
                        if (!CollectInferenceProfiles(body!.RootElement, anthropic, models))
                            return ProviderModelListing.Failed(AiProviderTestFailureKind.UnexpectedResponse);
                        next = body.RootElement.TryGetProperty("nextToken", out var token) && token.ValueKind == JsonValueKind.String
                            ? token.GetString()
                            : null;
                    }
                    if (next is null) break;
                    if (page == MaximumPages || models.Count >= MaximumModels)
                    {
                        truncated = true;
                        break;
                    }
                }
            }
            else if (listing == ModelListEndpoint.GeminiModels)
            {
                string? next = null;
                for (var page = 1; ; page++)
                {
                    var (failure, body) = await GetAsync(http, listing, endpoint,
                        "v1beta/models?pageSize=1000" + (next is null ? "" : "&pageToken=" + Uri.EscapeDataString(next)), timeout.Token);
                    if (failure is not null) return ProviderModelListing.Failed(failure.Value);
                    using (body)
                    {
                        if (!CollectGeminiModels(body!.RootElement, models))
                            return ProviderModelListing.Failed(AiProviderTestFailureKind.UnexpectedResponse);
                        next = String(body.RootElement, "nextPageToken") is { Length: > 0 } token ? token : null;
                    }
                    if (next is null) break;
                    if (page == MaximumPages || models.Count >= MaximumModels)
                    {
                        truncated = true;
                        break;
                    }
                }
            }
            else if (listing == ModelListEndpoint.FoundryCheck)
            {
                var (failure, body) = await GetAsync(http, listing, endpoint, "openai/v1/models", timeout.Token);
                if (failure is not null) return ProviderModelListing.Failed(failure.Value);
                using (body)
                {
                    if (!Collect(body!.RootElement, [])) return ProviderModelListing.Failed(AiProviderTestFailureKind.UnexpectedResponse);
                }
                return new() { Models = [], Truncated = false, Listed = false };
            }
            else if (listing == ModelListEndpoint.VertexCheck)
            {
                // {"endpoints": [...]}, or {} when the location has none.
                var (failure, body) = await GetAsync(http, listing, endpoint, "endpoints?pageSize=1", timeout.Token);
                if (failure is not null) return ProviderModelListing.Failed(failure.Value);
                using (body)
                {
                    if (body!.RootElement.ValueKind != JsonValueKind.Object)
                        return ProviderModelListing.Failed(AiProviderTestFailureKind.UnexpectedResponse);
                }
                return new() { Models = [], Truncated = false, Listed = false };
            }
            else
            {
                var (failure, body) = await GetAsync(http, listing, endpoint, "models", timeout.Token);
                if (failure is not null) return ProviderModelListing.Failed(failure.Value);
                using (body)
                {
                    if (!Collect(body!.RootElement, models)) return ProviderModelListing.Failed(AiProviderTestFailureKind.UnexpectedResponse);
                }
                if (listing == ModelListEndpoint.OpenRouterModels)
                {
                    var (keyFailure, keyBody) = await GetAsync(http, listing, endpoint, "key", timeout.Token);
                    keyBody?.Dispose();
                    if (keyFailure is not null) return ProviderModelListing.Failed(keyFailure.Value);
                }
            }

            var distinct = models.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return new()
            {
                Models = distinct.Take(MaximumModels).ToArray(),
                Truncated = truncated || distinct.Length > MaximumModels
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ProviderModelListing.Failed(AiProviderTestFailureKind.Unreachable);
        }
        // The connection closed while the response was read.
        catch (IOException)
        {
            return ProviderModelListing.Failed(AiProviderTestFailureKind.Unreachable);
        }
        catch (ProviderCredentialRejectedException)
        {
            return ProviderModelListing.Failed(AiProviderTestFailureKind.RejectedCredential);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return ProviderModelListing.Failed(AiProviderTestFailureKind.RateLimited);
        }
        catch (HttpRequestException error)
        {
            return ProviderModelListing.Failed(error.InnerException is ProviderEndpointBlockedException
                ? AiProviderTestFailureKind.Blocked : AiProviderTestFailureKind.Unreachable);
        }
    }

    private static async Task<(AiProviderTestFailureKind? Failure, JsonDocument? Body)> GetAsync(HttpClient http, ModelListEndpoint listing,
        string endpoint, string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint.TrimEnd('/') + "/" + path);
        if (listing == ModelListEndpoint.AnthropicModels) request.Headers.Add("anthropic-version", "2023-06-01");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return (AiProviderTestFailureKind.RejectedCredential, null);
        if (response.StatusCode == HttpStatusCode.TooManyRequests) return (AiProviderTestFailureKind.RateLimited, null);
        if (response.Content.Headers.ContentLength > MaximumResponseBytes) return (AiProviderTestFailureKind.UnexpectedResponse, null);

        var content = await ReadAsync(response, cancellationToken);
        if (response.StatusCode == HttpStatusCode.BadRequest && listing == ModelListEndpoint.GeminiModels && content is not null
            && GoogleErrors.Reason(content) == GoogleErrors.ApiKeyInvalid)
            return (AiProviderTestFailureKind.RejectedCredential, null);
        if (!response.IsSuccessStatusCode || content is null) return (AiProviderTestFailureKind.UnexpectedResponse, null);
        try
        {
            return (null, JsonDocument.Parse(content));
        }
        catch (JsonException)
        {
            return (AiProviderTestFailureKind.UnexpectedResponse, null);
        }
    }

    // The body up to the response size limit, or null when it is larger.
    private static async Task<byte[]?> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaximumResponseBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    // Model lists are {"data": [{"id": ...}, ...]}; IDs a profile could not name are skipped.
    private static bool Collect(JsonElement root, List<string> models)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var item in data.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                && id.GetString() is { } model && IsModelId(model))
                models.Add(model);
        return true;
    }

    // {"modelSummaries": [{"modelId": ..., "providerName": ...}, ...]}
    private static bool CollectFoundationModels(JsonElement root, bool anthropic, List<string> models)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("modelSummaries", out var summaries)
            || summaries.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var item in summaries.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Object && String(item, "modelId") is { } model && IsModelId(model)
                && string.Equals(String(item, "providerName"), "Anthropic", StringComparison.OrdinalIgnoreCase) == anthropic)
                models.Add(model);
        return true;
    }

    // {"inferenceProfileSummaries": [{"inferenceProfileId": ..., "status": "ACTIVE", "models": [{"modelArn": ".../anthropic.claude-..."}]}, ...]};
    // a profile's provider is that of the foundation models it routes to.
    private static bool CollectInferenceProfiles(JsonElement root, bool anthropic, List<string> models)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("inferenceProfileSummaries", out var summaries)
            || summaries.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var item in summaries.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || String(item, "inferenceProfileId") is not { } model || !IsModelId(model)
                || String(item, "status") != "ACTIVE" || !item.TryGetProperty("models", out var targets) || targets.ValueKind != JsonValueKind.Array)
                continue;
            var claude = targets.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.Object && String(x, "modelArn") is { } arn
                && arn.Contains("foundation-model/anthropic.", StringComparison.Ordinal));
            if (claude == anthropic) models.Add(model);
        }
        return true;
    }

    // {"models": [{"name": "models/gemini-...", "supportedGenerationMethods": ["generateContent", ...]}, ...]}; calls name the model ID
    // without the "models/" prefix. Models without generateContent, such as embedding models, are skipped.
    private static bool CollectGeminiModels(JsonElement root, List<string> models)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;
        // An empty page has no "models" property.
        if (!root.TryGetProperty("models", out var listed)) return true;
        if (listed.ValueKind != JsonValueKind.Array) return false;
        const string prefix = "models/";
        foreach (var item in listed.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Object && String(item, "name") is { } name && name.StartsWith(prefix, StringComparison.Ordinal)
                && IsModelId(name[prefix.Length..]) && item.TryGetProperty("supportedGenerationMethods", out var methods)
                && methods.ValueKind == JsonValueKind.Array
                && methods.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == "generateContent"))
                models.Add(name[prefix.Length..]);
        return true;
    }

    private static string? String(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsModelId(string model) =>
        model.Length is > 0 and <= AiRules.MaximumModelLength && model.All(c => c is > ' ' and < '\u007f');
}
