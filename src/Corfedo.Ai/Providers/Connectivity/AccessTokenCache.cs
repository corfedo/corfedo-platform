using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;

namespace Corfedo.Ai.Providers.Connectivity;

/// <summary>
/// OAuth 2.0 access tokens of one identity service's token endpoint, requested over a provider HTTP client without authentication, so token
/// requests pass the same egress checks as model calls. Tokens are cached per stored credential and scope and requested again five minutes
/// before they expire (halfway through shorter lifetimes); concurrent callers share one request. The endpoint answering 400 or 401 rejects
/// the credential, which fails with <see cref="ProviderCredentialRejectedException"/>; other failures fail with an
/// <see cref="HttpRequestException"/>.
/// </summary>
internal sealed class AccessTokenCache(HttpClient http, string service, string rejection)
{
    private const int MaximumResponseBytes = 64 << 10;
    private static readonly TimeSpan Refresh = TimeSpan.FromMinutes(5), Timeout = TimeSpan.FromSeconds(20);

    private readonly ConcurrentDictionary<(Guid Credential, string Scope), Lazy<Task<Token>>> _tokens = new();

    private sealed record Token
    {
        public required string AccessToken { get; init; }
        public required DateTimeOffset RefreshAt { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
    }

    /// <summary>
    /// An access token of the stored credential <paramref name="credentialId"/> for <paramref name="scope"/>, requested with the token request
    /// <paramref name="request"/> builds at the time it is given.
    /// </summary>
    public async ValueTask<string> GetAsync(Guid credentialId, string scope, Func<DateTimeOffset, HttpRequestMessage> request, TimeProvider time,
        CancellationToken cancellationToken)
    {
        var key = (credentialId, scope);
        while (true)
        {
            var entry = _tokens.GetOrAdd(key, _ => new(() => RequestAsync(request, time)));
            Token token;
            try { token = await entry.Value.WaitAsync(cancellationToken); }
            catch when (!cancellationToken.IsCancellationRequested)
            {
                _tokens.TryRemove(new(key, entry));
                throw;
            }
            if (time.GetUtcNow() < token.RefreshAt) return token.AccessToken;
            // An expiring token is replaced once; callers that raced to remove it retry with the replacement.
            _tokens.TryRemove(new(key, entry));
            RemoveExpired(time.GetUtcNow());
        }
    }

    // Replaced credentials leave their tokens behind until they expire.
    private void RemoveExpired(DateTimeOffset now)
    {
        foreach (var entry in _tokens)
            if (entry.Value is { IsValueCreated: true, Value.IsCompletedSuccessfully: true } && entry.Value.Value.Result.ExpiresAt <= now) _tokens.TryRemove(entry);
    }

    // The request is not tied to the first caller's cancellation, because later callers wait for the same token.
    private async Task<Token> RequestAsync(Func<DateTimeOffset, HttpRequestMessage> build, TimeProvider time)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        var requested = time.GetUtcNow();
        using var request = build(requested);
        HttpResponseMessage response;
        try { response = await http.SendAsync(request, timeout.Token); }
        catch (OperationCanceledException error) when (timeout.IsCancellationRequested)
        {
            throw new HttpRequestException($"The {service} token endpoint did not respond in time.", error);
        }
        using (response)
        {
            // Unknown accounts, wrong secrets and bad signatures are 400 or 401; the error body says which, but every one needs a new credential.
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized) throw new ProviderCredentialRejectedException(rejection);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"The {service} token endpoint answered {(int)response.StatusCode}.", null, response.StatusCode);
            var body = await response.Content.ReadAsByteArrayAsync(timeout.Token);
            if (body.Length > MaximumResponseBytes) throw new HttpRequestException($"The {service} token response is too large.");
            try
            {
                using var json = JsonDocument.Parse(body);
                var root = json.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("access_token", out var token) && token.ValueKind == JsonValueKind.String
                    && token.GetString() is { Length: > 0 } accessToken && root.TryGetProperty("expires_in", out var expires)
                    && expires.ValueKind == JsonValueKind.Number && expires.TryGetInt64(out var seconds) && seconds > 0)
                {
                    var lifetime = TimeSpan.FromSeconds(Math.Min(seconds, 86_400));
                    return new()
                    {
                        AccessToken = accessToken, RefreshAt = requested + (lifetime > 2 * Refresh ? lifetime - Refresh : lifetime / 2),
                        ExpiresAt = requested + lifetime,
                    };
                }
            }
            catch (JsonException) { }
            throw new HttpRequestException($"The {service} token response has no access token.");
        }
    }
}

/// <summary>A credential the provider's identity service rejected before any provider call was made.</summary>
public sealed class ProviderCredentialRejectedException(string message) : Exception(message);
