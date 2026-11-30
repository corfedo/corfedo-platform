using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;

namespace Corfedo.Runtime.Security;

public enum AssertionKind { None, Direct, RunBound }

/// <summary>
/// The immediate sender of an invocation: a workload of this process for local calls, or an authenticated remote workload for remote calls.
/// Its role decides which operations it may invoke. Its assertion kind states which authorities it may assert, its channels which channels it
/// may assert them for, and its origins which journeys a direct assertion may name: its channels unless stated otherwise.
/// </summary>
public sealed record InvocationCaller
{
    [SetsRequiredMembers]
    public InvocationCaller(PlatformRole role, AssertionKind assertion, ChannelSet channels)
    {
        Role = role;
        Assertion = assertion;
        Channels = channels;
        Origins = channels;
    }

    public required PlatformRole Role { get; init; }
    public required AssertionKind Assertion { get; init; }
    public required ChannelSet Channels { get; init; }
    public required ChannelSet Origins { get; init; }
    public bool Remote { get; init; }
}

/// <summary>
/// The caller policy: the sending workloads, the roles that invoke actor or agent operations, each with the one assertion kind and the channels
/// it may assert them for. The AI executor and the script role send a run's tool calls, run-bound on the AI channel. The issuer completes
/// sign-ins that Web or its own authorization page started, so it asserts either as the origin.
/// The same policy applies to a workload's local calls and to its remote calls. Other roles send no actor invocations.
/// </summary>
public static class Workloads
{
    public static InvocationCaller? Caller(PlatformRole role) => role switch
    {
        PlatformRole.Web => Of(role, AssertionKind.Direct, ChannelSet.Browser),
        PlatformRole.Api => Of(role, AssertionKind.Direct, ChannelSet.Api),
        PlatformRole.Mcp => Of(role, AssertionKind.Direct, ChannelSet.Mcp),
        PlatformRole.AiExecutor or PlatformRole.AiScripts => Of(role, AssertionKind.RunBound, ChannelSet.Ai),
        PlatformRole.Issuer => Of(role, AssertionKind.Direct, ChannelSet.Issuer) with { Origins = ChannelSet.Browser | ChannelSet.Issuer },
        PlatformRole.Integrations => Of(role, AssertionKind.Direct, ChannelSet.Integration),
        _ => null
    };

    /// <summary>The policy of a remote caller of a sending role: its workload's.</summary>
    public static InvocationCaller Remote(PlatformRole role) =>
        (Caller(role) ?? throw new ArgumentException($"{PlatformRoles.Name(role)} sends no invocations.", nameof(role))) with { Remote = true };

    private static InvocationCaller Of(PlatformRole role, AssertionKind assertion, ChannelSet channels) => new(role, assertion, channels);
}

public sealed record TrustedInvocation
{
    [SetsRequiredMembers]
    public TrustedInvocation(InvocationCaller caller, InvocationAuthority authority)
    {
        Caller = caller;
        Authority = authority;
    }

    public required InvocationCaller Caller { get; init; }
    public required InvocationAuthority Authority { get; init; }
}

/// <summary>How the internal listener authenticates callers: by TLS client certificate bound to the workload token, or by the token alone.</summary>
public enum WorkloadCallerAuthentication { Certificate, Token }

/// <summary>
/// An admitted remote caller: its caller policy and profile, the token's leaf certificate with the intermediates its <c>x5c</c> carried, and the
/// token's expiry. With <see cref="WorkloadCallerAuthentication.Certificate"/> the leaf is the connection's client certificate.
/// </summary>
public sealed record WorkloadAdmission
{
    public required InvocationCaller Caller { get; init; }
    public required string Profile { get; init; }
    public required X509Certificate2 Certificate { get; init; }
    public required IReadOnlyList<X509Certificate2> Intermediates { get; init; }
    public required DateTimeOffset TokenExpires { get; init; }
}

/// <summary>A connection's TLS client certificate and its SHA-256, which every workload token on the connection must be bound to.</summary>
public sealed record WorkloadConnection
{
    public required X509Certificate2 Certificate { get; init; }
    public required string CertificateSha256 { get; init; }
}

/// <summary>
/// Remote callers of the internal listener. A workload identity names the profile its process serves; the roles it may call as are that
/// profile's sending roles, from the profile → roles map Host passes in. Every call carries a workload token
/// (<see cref="WorkloadTokenValidator"/>); with <see cref="WorkloadCallerAuthentication.Certificate"/> the token's leaf must be the connection's
/// TLS client certificate, so the connection's certificate is validated with the token, through the intermediates of its <c>x5c</c>, under the
/// current trust set. Admitted tokens are cached per trust generation (<see cref="WorkloadTokenCache"/>) and validated again after the trust
/// set changed.
/// </summary>
public sealed class WorkloadTrust
{
    private readonly WorkloadCredentials _credentials;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<PlatformRole>> _profiles;
    private readonly WorkloadTokenValidator _validator;
    private readonly WorkloadTokenCache _cache;
    private readonly TimeProvider _time;

    public WorkloadTrust(WorkloadCredentials credentials, IReadOnlyDictionary<string, IReadOnlyList<PlatformRole>> profiles,
        WorkloadCallerAuthentication authentication, InvocationLifetimeOptions lifetime, TimeProvider time, WorkloadTokenCache? cache = null)
    {
        _credentials = credentials;
        _profiles = profiles;
        Authentication = authentication;
        _time = time;
        _validator = new(credentials, profiles, lifetime, time);
        _cache = cache ?? new();
    }

    public WorkloadCallerAuthentication Authentication { get; }
    public WorkloadCredentials Credentials => _credentials;

    /// <summary>
    /// Validates a client certificate at the TLS handshake, through the <paramref name="intermediates"/> the client sent: a current workload
    /// certificate under the CA bundle naming a declared profile.
    /// </summary>
    public bool AdmitsConnection(X509Certificate2? certificate, IEnumerable<X509Certificate2> intermediates) =>
        certificate is not null && Validate(certificate, intermediates, out _) is null;

    /// <summary>The connection's client certificate: <paramref name="cached"/> when it holds the same certificate.</summary>
    public static WorkloadConnection Connection(X509Certificate2? certificate, WorkloadConnection? cached)
    {
        if (cached is not null && ReferenceEquals(cached.Certificate, certificate)) return cached;
        if (certificate is null)
            throw WorkloadTokenValidator.Rejected("A workload client certificate is required.");
        return new() { Certificate = certificate, CertificateSha256 = certificate.GetCertHashString(HashAlgorithmName.SHA256) };
    }

    /// <summary>
    /// Admits a call to <paramref name="owner"/> with <paramref name="token"/>, on a connection whose validated client certificate is
    /// <paramref name="connection"/> (required with <see cref="WorkloadCallerAuthentication.Certificate"/>). Fails with
    /// <see cref="FailureCode.Unauthenticated"/>.
    /// </summary>
    public async ValueTask<WorkloadAdmission> AdmitAsync(string? token, WorkloadConnection? connection, PlatformRole owner)
    {
        if (Authentication == WorkloadCallerAuthentication.Certificate && connection is null)
            throw WorkloadTokenValidator.Rejected("A workload client certificate is required.");
        var now = _time.GetUtcNow();
        var generation = _credentials.Trust.Generation;
        string? key = token is { Length: <= WorkloadTokenValidator.MaximumBytes } ? WorkloadTokenCache.Key(token) : null;
        var validated = key is null ? null : _cache.Find(key, generation, now);
        if (validated is null)
        {
            validated = await _validator.ValidateAsync(token, owner);
            Bind(validated, connection);
            _cache.Add(key!, validated, generation, now);
        }
        else
        {
            _validator.Check(validated, owner, now);
            Bind(validated, connection);
        }

        return new()
        {
            Caller = Workloads.Remote(validated.Role),
            Profile = validated.Profile,
            Certificate = validated.Certificate,
            Intermediates = validated.Intermediates,
            TokenExpires = validated.Expires
        };
    }

    /// <summary>
    /// Whether an admitted stream's caller is still current: its certificate is valid now, within the leaf rules and the current trust set,
    /// and names the same profile.
    /// </summary>
    public bool Current(WorkloadAdmission admission) =>
        Validate(admission.Certificate, admission.Intermediates, out var profile) is null && profile == admission.Profile;

    private void Bind(ValidatedWorkloadToken token, WorkloadConnection? connection)
    {
        if (Authentication == WorkloadCallerAuthentication.Certificate && token.CertificateSha256 != connection!.CertificateSha256)
            throw WorkloadTokenValidator.Rejected("The workload token is not bound to the connection's client certificate.");
    }

    private string? Validate(X509Certificate2 certificate, IEnumerable<X509Certificate2> intermediates, out string? profile)
    {
        profile = null;
        if (!WorkloadCertificates.Chains(_credentials.Trust.Authorities, certificate, intermediates, WorkloadCertificates.ClientAuthentication, _time.GetUtcNow()))
            return "is not trusted or not valid now";
        profile = WorkloadCertificates.Profile(certificate, _credentials.TrustDomain, out var problem);
        if (profile is null) return problem;
        return _profiles.ContainsKey(profile) ? null : $"names undeclared profile {profile}";
    }
}
