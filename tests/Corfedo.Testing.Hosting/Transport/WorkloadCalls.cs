using System.Security.Cryptography.X509Certificates;
using Corfedo.Client.Transport;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Corfedo.Testing.Hosting.Transport;

/// <summary>
/// A test caller's route to one owner over a channel it owns: a workload token for its role and the owner, signed with its identity and
/// renewed at half its lifetime, on every lease. The channel is never retired.
/// </summary>
public sealed class TestRoute(GrpcChannel channel, WorkloadIdentity identity, PlatformRole role, PlatformRole owner, TimeProvider? time = null) : IRemoteRoute
{
    private readonly CallInvoker _invoker = channel.CreateCallInvoker();
    private readonly Lock _gate = new();
    private (string Token, DateTimeOffset RenewAt)? _token;

    public RemoteLease Acquire() => new(_invoker, Token(), CancellationToken.None, () => { });

    private string Token()
    {
        var now = (time ?? TimeProvider.System).GetUtcNow();
        lock (_gate)
        {
            if (_token is { } held && now < held.RenewAt) return held.Token;
            var token = WorkloadTokens.Create(identity, role, owner, now);
            _token = (token, now + (WorkloadTokens.Expiry(identity, now) - now) / 2);
            return token;
        }
    }
}

/// <summary>Remote calls of test callers through the production transport.</summary>
public static class WorkloadCalls
{
    /// <summary>The channel to <paramref name="address"/> that presents <paramref name="identity"/> and trusts servers under <paramref name="root"/>.</summary>
    public static GrpcChannel Channel(Uri address, WorkloadIdentity identity, X509Certificate2 root) =>
        RemoteChannel.Create(address, identity.TlsContext, () => [root]);

    /// <summary>
    /// A gateway that calls the owner of each operation over <paramref name="channel"/> as <paramref name="role"/> of <paramref name="identity"/>,
    /// with a token for that owner.
    /// </summary>
    public static IGateway Gateway(GrpcChannel channel, WorkloadIdentity identity, PlatformRole role, OperationMethods methods,
        OperationCatalogue catalogue, TimeProvider? time = null) =>
        new WorkloadGateway(catalogue, new[] { PlatformRole.Gateway, PlatformRole.AiApi, PlatformRole.AiScripts }.ToDictionary(owner => owner,
            owner => (IGateway)new RemoteGateway(new TestRoute(channel, identity, role, owner, time), methods)));
}

/// <summary>Workload tokens with a chosen validity, for tests of expiry.</summary>
public static class TestTokens
{
    public static string Create(WorkloadIdentity identity, PlatformRole role, PlatformRole owner, DateTimeOffset issued, DateTimeOffset expires)
    {
        var key = identity.Certificate.GetECDsaPrivateKey()!;
        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(
            new SecurityTokenDescriptor
            {
                TokenType = WorkloadTokens.Type,
                SigningCredentials = new(new ECDsaSecurityKey(key) { CryptoProviderFactory = new() { CacheSignatureProviders = false } },
                    SecurityAlgorithms.EcdsaSha256),
                AdditionalHeaderClaims = new Dictionary<string, object> { ["x5c"] = new[] { Convert.ToBase64String(identity.Certificate.RawData) } },
                Claims = new Dictionary<string, object> { [JwtRegisteredClaimNames.Sub] = identity.SpiffeId, [WorkloadTokens.RoleClaim] = PlatformRoles.Name(role) },
                Audience = SpiffeIds.Owner(identity.TrustDomain, owner), IssuedAt = issued.UtcDateTime, Expires = expires.UtcDateTime
            });
    }
}
