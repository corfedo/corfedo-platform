using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Corfedo.Runtime.Hosting;
using Microsoft.Extensions.Logging;

namespace Corfedo.Runtime.Security;

/// <summary>
/// The process's workload certificate with its key and the intermediates after it in the certificate file, and the SPIFFE ID it carries.
/// It is used for outgoing TLS, the internal listener and workload token signing; <see cref="TlsContext"/> presents the certificate with its
/// intermediates in TLS handshakes.
/// </summary>
public sealed class WorkloadIdentity
{
    public WorkloadIdentity(X509Certificate2 certificate, IReadOnlyList<X509Certificate2> intermediates, string trustDomain, string profile)
    {
        Certificate = certificate;
        Intermediates = intermediates;
        TrustDomain = trustDomain;
        Profile = profile;
        SpiffeId = SpiffeIds.Profile(trustDomain, profile);
        NotAfter = new DateTimeOffset(certificate.NotAfter.ToUniversalTime());
        TlsContext = SslStreamCertificateContext.Create(certificate, [.. intermediates], offline: true);
    }

    public X509Certificate2 Certificate { get; }
    public IReadOnlyList<X509Certificate2> Intermediates { get; }
    public string TrustDomain { get; }
    public string Profile { get; }
    public string SpiffeId { get; }
    public DateTimeOffset NotAfter { get; }
    public SslStreamCertificateContext TlsContext { get; }
}

/// <summary>The CA bundle in effect and its generation, which advances with every change of the bundle.</summary>
public sealed class WorkloadTrustSet
{
    internal WorkloadTrustSet(X509Certificate2Collection authorities, long generation)
    {
        Authorities = authorities;
        Generation = generation;
    }

    public X509Certificate2Collection Authorities { get; }
    public long Generation { get; }
}

/// <summary>A change of the loaded credentials: a new identity, or a new trust set that removed at least one CA or only added CAs.</summary>
public enum WorkloadCredentialChange { Identity, TrustRemoved, TrustAdded }

/// <summary>The files of the workload credentials (<c>Workload:*</c>) and the profile this process serves.</summary>
public sealed record WorkloadCredentialFiles
{
    public required string TrustDomain { get; init; }
    public required string CertificateAuthorities { get; init; }
    public required string Certificate { get; init; }
    public required string Key { get; init; }
    /// <summary>The profile this process serves, which its identity must name; null for a test composition without a selected profile.</summary>
    public string? ServedProfile { get; init; }
}

/// <summary>
/// The workload credentials of the process, as two independent file sets polled at startup and then every <see cref="PollInterval"/>:
/// the trust set (<c>Workload:CertificateAuthorities</c>, a PEM bundle of CA certificates) and the identity (<c>Workload:Certificate</c> and
/// <c>Workload:Key</c>). A trust set takes effect whenever it parses as one or more CA certificates, even when the process's own certificate
/// no longer chains to it; each change advances the trust generation. An identity is replaced when its certificate parses, its key matches,
/// and it meets the leaf rules and names the served profile in the trust domain; a failed update keeps the last loaded identity. At startup
/// either failure, or an identity outside the trust set, fails construction. After startup, failed updates and an identity outside the
/// trust set make the process unready (<c>workload</c>), and every failed update logs <c>workload_identity_reload</c>.
/// </summary>
public sealed class WorkloadCredentials : IReadinessContribution, IDisposable
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(60);
    /// <summary>The name under which readiness reports the problems.</summary>
    public const string ReadinessName = "workload";

    public const string TrustSet = "trust", IdentitySet = "identity";

    /// <summary>A readiness problem: the file set (<c>trust</c> or <c>identity</c>), its path and what is wrong.</summary>
    public sealed record Problem
    {
        public required string Set { get; init; }
        public required string Path { get; init; }
        public required string Detail { get; init; }
    }

    private readonly WorkloadCredentialFiles _files;
    private readonly ILogger _logger;
    private readonly ITimer? _timer;
    private readonly Lock _gate = new();
    private byte[] _trustContent = [], _identityContent = [];
    private Problem? _trustFailure, _identityFailure;
    private volatile WorkloadTrustSet _trust;
    private volatile WorkloadIdentity _identity;

    public WorkloadCredentials(WorkloadCredentialFiles files, TimeProvider time, ILogger<WorkloadCredentials> logger) : this(files, time, logger, poll: true) { }

    internal WorkloadCredentials(WorkloadCredentialFiles files, TimeProvider time, ILogger logger, bool poll)
    {
        if (!SpiffeIds.IsTrustDomain(files.TrustDomain))
            throw new InvalidOperationException($"{WorkloadSettingKeys.TrustDomain} must be a SPIFFE trust domain: lowercase letters, digits, dots, hyphens and underscores.");
        _files = files;
        _logger = logger;
        _trustContent = Read(files.CertificateAuthorities);
        _trust = new(LoadTrust(_trustContent) is { } authorities ? authorities
            : throw new InvalidOperationException($"{WorkloadSettingKeys.CertificateAuthorities} ({files.CertificateAuthorities}) holds no CA certificate."), 1);
        _identityContent = IdentityContent();
        _identity = LoadIdentity(out var problem) ?? throw new InvalidOperationException($"{WorkloadSettingKeys.Certificate} ({files.Certificate}) {problem}.");
        if (!Trusted(_identity, _trust))
            throw new InvalidOperationException($"{WorkloadSettingKeys.Certificate} ({files.Certificate}) is not issued under {WorkloadSettingKeys.CertificateAuthorities}.");
        if (poll) _timer = time.CreateTimer(_ => Poll(), null, PollInterval, PollInterval);
    }

    public string TrustDomain => _files.TrustDomain;
    public WorkloadIdentity Identity => _identity;
    public WorkloadTrustSet Trust => _trust;

    /// <summary>Raised after a new identity or trust set is in effect, outside any lock.</summary>
    public event Action<WorkloadCredentialChange>? Changed;

    public IReadOnlyList<Problem> Problems
    {
        get
        {
            lock (_gate)
            {
                var problems = new List<Problem>();
                if (_trustFailure is not null) problems.Add(_trustFailure);
                if (_identityFailure is not null) problems.Add(_identityFailure);
                if (!Trusted(_identity, _trust))
                    problems.Add(new() { Set = IdentitySet, Path = _files.Certificate, Detail = "is not issued under the trusted CAs" });
                return problems;
            }
        }
    }

    public ValueTask<ReadinessResult> ReadAsync(CancellationToken cancellationToken) => ValueTask.FromResult(Problems is { Count: > 0 } problems
        ? new ReadinessResult { Unready = true, Name = ReadinessName, Detail = problems } : ReadinessResult.Ready);

    /// <summary>Reads both file sets once and applies each that changed since it was last read.</summary>
    public void Poll()
    {
        var changes = new List<WorkloadCredentialChange>();
        lock (_gate)
        {
            var trust = Read(_files.CertificateAuthorities);
            if (!trust.AsSpan().SequenceEqual(_trustContent))
            {
                _trustContent = trust;
                if (LoadTrust(trust) is { } authorities)
                {
                    var removed = _trust.Authorities.Any(old => !authorities.Contains(old));
                    _trust = new(authorities, _trust.Generation + 1);
                    _trustFailure = null;
                    changes.Add(removed ? WorkloadCredentialChange.TrustRemoved : WorkloadCredentialChange.TrustAdded);
                }
                else Fail(ref _trustFailure, TrustSet, _files.CertificateAuthorities, "holds no CA certificate");
            }

            var identity = IdentityContent();
            if (!identity.AsSpan().SequenceEqual(_identityContent))
            {
                _identityContent = identity;
                if (LoadIdentity(out var problem) is { } loaded)
                {
                    _identity = loaded;
                    _identityFailure = null;
                    changes.Add(WorkloadCredentialChange.Identity);
                }
                else Fail(ref _identityFailure, IdentitySet, _files.Certificate, problem!);
            }
        }

        foreach (var change in changes) Changed?.Invoke(change);
    }

    private void Fail(ref Problem? failure, string set, string path, string detail)
    {
        failure = new() { Set = set, Path = path, Detail = detail };
        _logger.ReloadFailed(set, path, detail);
    }

    private static bool Trusted(WorkloadIdentity identity, WorkloadTrustSet trust) =>
        WorkloadCertificates.Chains(trust.Authorities, identity.Certificate, identity.Intermediates, WorkloadCertificates.ClientAuthentication, at: null);

    private static X509Certificate2Collection? LoadTrust(byte[] content)
    {
        var authorities = new X509Certificate2Collection();
        try
        {
            authorities.ImportFromPem(System.Text.Encoding.UTF8.GetString(content));
        }
        catch (CryptographicException)
        {
            return null;
        }

        return authorities.Count > 0 && authorities.All(certificate =>
            certificate.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault() is { CertificateAuthority: true }) ? authorities : null;
    }

    private WorkloadIdentity? LoadIdentity(out string? problem)
    {
        X509Certificate2 certificate;
        var chain = new X509Certificate2Collection();
        try
        {
            certificate = X509Certificate2.CreateFromPemFile(_files.Certificate, _files.Key);
            chain.ImportFromPemFile(_files.Certificate);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException)
        {
            problem = $"cannot be loaded with {WorkloadSettingKeys.Key}: {error.Message}";
            return null;
        }

        var profile = WorkloadCertificates.Profile(certificate, _files.TrustDomain, out problem);
        if (profile is null) return null;
        if (WorkloadTokens.Algorithm(certificate) is null)
        {
            problem = "has a key other than RSA or ECDSA P-256";
            return null;
        }

        if (_files.ServedProfile is { } served && profile != served)
        {
            problem = $"names profile {profile}, not the served profile {served}";
            return null;
        }

        return new(certificate, [.. chain.Skip(1)], _files.TrustDomain, profile);
    }

    private byte[] IdentityContent() => [.. Read(_files.Certificate), .. Read(_files.Key)];

    private static byte[] Read(string path)
    {
        try
        {
            return File.ReadAllBytes(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public void Dispose() => _timer?.Dispose();
}

internal static partial class WorkloadCredentialsLog
{
    [LoggerMessage(EventName = "workload_identity_reload", Level = LogLevel.Error,
        Message = "Workload {set} reload failed: {path} {problem}; the previous {set} stays in effect.")]
    internal static partial void ReloadFailed(this ILogger logger, string set, string path, string problem);
}
