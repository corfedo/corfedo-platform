using System.Net.Http.Headers;
using Corfedo.Ai.Providers.Catalog;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Providers.Connectivity;

/// <summary>Authenticates each request of one provider connection before it is sent.</summary>
public interface IProviderAuthenticator
{
    ValueTask AuthenticateAsync(HttpRequestMessage request, CancellationToken cancellationToken);
}

/// <summary>A connection's stored credential: the secret envelope it was read from, which identifies it for token caching, and its value.</summary>
public sealed record StoredProviderCredential
{
    public required Guid Id { get; init; }
    public required AiProviderCredential Credential { get; init; }

    public override string ToString() => $"StoredProviderCredential {{ Id = {Id}, Kind = {Credential.Kind} }}";
}

/// <summary>The authenticator of a connection's credential; SDK clients send no credential of their own.</summary>
public static class ProviderAuthentication
{
    /// <summary>Adds nothing: for requests that carry their credential in the body, such as token requests.</summary>
    public static IProviderAuthenticator None { get; } = new NoAuthenticator();

    /// <summary>Authenticates the model calls of a protocol.</summary>
    public static IProviderAuthenticator ForModelCalls(AiProviderSettings settings, AiProviderProtocolKind protocol, StoredProviderCredential credential,
        EntraTokens entra, GoogleTokens google, TimeProvider time)
    {
        var service = ProviderServices.Of(settings.Kind);
        return For(service, settings, service.ProtocolKeyHeaders.GetValueOrDefault(protocol, service.KeyHeader), credential, entra, google, time);
    }

    /// <summary>Authenticates the requests that list the service's models.</summary>
    public static IProviderAuthenticator ForModelList(AiProviderSettings settings, StoredProviderCredential credential, EntraTokens entra,
        GoogleTokens google, TimeProvider time)
    {
        var service = ProviderServices.Of(settings.Kind);
        return For(service, settings, service.KeyHeader, credential, entra, google, time);
    }

    private static IProviderAuthenticator For(ProviderService service, AiProviderSettings settings, ProviderKeyHeader header,
        StoredProviderCredential stored, EntraTokens entra, GoogleTokens google, TimeProvider time)
    {
        service.RequireCredential(stored.Credential.Kind);
        return stored.Credential switch
        {
            AiProviderApiKey key => new ApiKeyAuthenticator(header, key.Key),
            AiProviderAwsAccessKey key when service.Signing is { } signing => new AwsSignatureAuthenticator(key, signing.Region(settings), signing.Service, time),
            AiProviderAzureServicePrincipal principal when service.EntraScope is { } scope =>
                new BearerTokenAuthenticator(cancellationToken => entra.GetAsync(stored.Id, principal, scope, time, cancellationToken)),
            AiProviderGoogleServiceAccountKey key when service.GoogleScope is { } scope =>
                new BearerTokenAuthenticator(cancellationToken => google.GetAsync(stored.Id, key, scope, time, cancellationToken)),
            _ => throw new ArgumentOutOfRangeException(nameof(stored), stored.Credential.Kind, "No authenticator exists for this credential kind.")
        };
    }

    private sealed class NoAuthenticator : IProviderAuthenticator
    {
        public ValueTask AuthenticateAsync(HttpRequestMessage request, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed class ApiKeyAuthenticator(ProviderKeyHeader header, string key) : IProviderAuthenticator
    {
        public ValueTask AuthenticateAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            switch (header)
            {
                case ProviderKeyHeader.XApiKey: request.Headers.Add("x-api-key", key); break;
                case ProviderKeyHeader.ApiKey: request.Headers.Add("api-key", key); break;
                case ProviderKeyHeader.GoogApiKey: request.Headers.Add("x-goog-api-key", key); break;
                default: request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key); break;
            }
            return ValueTask.CompletedTask;
        }
    }

    // Sends an OAuth access token of the credential.
    private sealed class BearerTokenAuthenticator(Func<CancellationToken, ValueTask<string>> token) : IProviderAuthenticator
    {
        public async ValueTask AuthenticateAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await token(cancellationToken));
    }

    // Signs the host, the date and the body's hash, so the body is buffered first; headers added later by the transport are not signed.
    private sealed class AwsSignatureAuthenticator(AiProviderAwsAccessKey key, string region, string service, TimeProvider time) : IProviderAuthenticator
    {
        public async ValueTask AuthenticateAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri ?? throw new InvalidOperationException("A provider request has an absolute URI.");
            var payload = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            if (request.Content is not null)
            {
                // The buffered body replaces the original content, which may be readable only once.
                var buffered = new ByteArrayContent(payload);
                foreach (var header in request.Content.Headers) buffered.Headers.TryAddWithoutValidation(header.Key, header.Value);
                request.Content.Dispose();
                request.Content = buffered;
            }
            var host = uri.IsDefaultPort ? uri.IdnHost : $"{uri.IdnHost}:{uri.Port}";
            var signature = AwsSignatureV4.Sign(new()
            {
                Method = request.Method.Method, Path = uri.AbsolutePath, Query = uri.Query.TrimStart('?'), Headers = [new("host", host)],
                PayloadHash = AwsSignatureV4.Hash(payload)
            }, key.AccessKeyId, key.SecretAccessKey, region, service, time.GetUtcNow());
            request.Headers.Remove(AwsSignatureV4.DateHeader);
            request.Headers.TryAddWithoutValidation(AwsSignatureV4.DateHeader, signature.Timestamp);
            request.Headers.Authorization = new(AwsSignatureV4.Algorithm, signature.Authorization[(AwsSignatureV4.Algorithm.Length + 1)..]);
        }
    }
}
