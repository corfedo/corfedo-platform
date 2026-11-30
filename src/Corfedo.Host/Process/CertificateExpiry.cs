using System.Security.Cryptography.X509Certificates;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Security;

namespace Corfedo.Host.Process;

/// <summary>
/// Checks the certificates the process serves or presents and the CA certificates it trusts for workload connections, at
/// startup and then hourly. Each certificate that needs attention logs one <c>certificate_expiry</c> event, the same event
/// with the same fields and thresholds as the engine: a warning within the certificate's <see cref="WarningWindow"/> before
/// expiry and an error once it is expired or not yet valid. Expired, not-yet-valid and unreadable certificates make the process unready and are named in
/// the readiness response (<c>certificates</c>); they never fail liveness, because a restart cannot fix them.
/// </summary>
public sealed class CertificateExpiry : BackgroundService, IReadinessContribution
{
    /// <summary>The longest warning window in days, which applies to certificates valid for 150 days or more.</summary>
    public const int WarningDays = 30;
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(1);

    /// <summary>
    /// How long before its expiry a certificate valid for <paramref name="lifetime"/> (<c>NotAfter</c> − <c>NotBefore</c>) is
    /// <c>expires_soon</c>: one fifth of the lifetime, at most <see cref="WarningDays"/> days. A one-year certificate warns 30 days
    /// ahead, a 90-day certificate 18 days ahead and a 24-hour certificate 4 hours 48 minutes ahead, so a certificate that an
    /// automated issuer replaces at two thirds of its lifetime warns only when a renewal did not happen.
    /// </summary>
    public static TimeSpan WarningWindow(TimeSpan lifetime) =>
        TimeSpan.FromTicks(Math.Min(lifetime.Ticks / 5, TimeSpan.FromDays(WarningDays).Ticks));

    /// <summary>A PEM file and its use: <c>served</c> by a listener, <c>presented</c> as a client identity or <c>trusted</c> as a CA.</summary>
    public sealed record Watched
    {
        public required string Usage { get; init; }
        public required string Path { get; init; }
    }

    /// <summary>A certificate that fails readiness; <see cref="Problem"/> is <c>expired</c>, <c>not_yet_valid</c> or <c>unreadable</c>.</summary>
    public sealed record Failure
    {
        public required string Usage { get; init; }
        public required string Path { get; init; }
        public required string Subject { get; init; }
        public required DateTimeOffset? NotAfter { get; init; }
        public required int? DaysRemaining { get; init; }
        public required string Problem { get; init; }
    }

    private readonly string _role;
    private readonly IReadOnlyList<Watched> _files;
    private readonly TimeProvider _time;
    private readonly ILogger<CertificateExpiry> _logger;
    private volatile IReadOnlyList<Failure> _failures;

    public CertificateExpiry(string role, IReadOnlyList<Watched> files, TimeProvider time, ILogger<CertificateExpiry> logger)
    {
        _role = role;
        _files = files;
        _time = time;
        _logger = logger;
        _failures = Check(_role, _files, _time.GetUtcNow(), _logger);
    }

    public IReadOnlyList<Failure> Failures => _failures;

    public ValueTask<ReadinessResult> ReadAsync(CancellationToken cancellationToken) => ValueTask.FromResult(_failures is { Count: > 0 } failures
        ? new ReadinessResult { Unready = true, Name = "certificates", Detail = failures } : ReadinessResult.Ready);

    /// <summary>
    /// The certificate files registered by the composed components whose keys have a configured path, once per usage and path.
    /// </summary>
    public static IReadOnlyList<Watched> Registered(IEnumerable<CertificateFile> files, IConfiguration configuration) =>
        files.Select(file => (file.Usage, Path: configuration[file.Key])).Where(file => file.Path is { Length: > 0 }).Distinct()
            .Select(file => new Watched { Usage = file.Usage, Path = file.Path! }).ToArray();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(CheckInterval, _time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
            _failures = Check(_role, _files, _time.GetUtcNow(), _logger);
    }

    public static IReadOnlyList<Failure> Check(string role, IEnumerable<Watched> files, DateTimeOffset now, ILogger logger)
    {
        var failures = new List<Failure>();
        foreach (var file in files)
        {
            X509Certificate2Collection certificates = [];
            try
            {
                certificates.ImportFromPemFile(file.Path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                logger.Unreadable(role, file.Usage, file.Path, error.Message);
                failures.Add(new() { Usage = file.Usage, Path = file.Path, Subject = "", NotAfter = null, DaysRemaining = null, Problem = "unreadable" });
                continue;
            }

            if (certificates.Count == 0)
            {
                logger.Unreadable(role, file.Usage, file.Path, "the file contains no certificates");
                failures.Add(new() { Usage = file.Usage, Path = file.Path, Subject = "", NotAfter = null, DaysRemaining = null, Problem = "unreadable" });
            }

            foreach (var certificate in certificates)
            {
                using var _ = certificate;
                var notBefore = new DateTimeOffset(certificate.NotBefore.ToUniversalTime());
                var notAfter = new DateTimeOffset(certificate.NotAfter.ToUniversalTime());
                var days = (int)Math.Floor((notAfter - now).TotalDays);
                var text = notAfter.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
                var problem = now > notAfter ? "expired" : now < notBefore ? "not_yet_valid" : null;
                if (problem is not null)
                    failures.Add(new() { Usage = file.Usage, Path = file.Path, Subject = certificate.Subject, NotAfter = notAfter, DaysRemaining = days, Problem = problem });
                var (level, state) = problem is not null ? (LogLevel.Error, problem)
                    : notAfter - now < WarningWindow(notAfter - notBefore) ? (LogLevel.Warning, "expires_soon") : (LogLevel.Debug, "valid");
                logger.Expiry(level, role, file.Usage, file.Path, certificate.Subject, text, days, state);
            }
        }

        return failures;
    }
}

internal static partial class CertificateExpiryLog
{
    /// <summary><paramref name="state"/> is <c>valid</c>, <c>expires_soon</c>, <c>expired</c> or <c>not_yet_valid</c>.</summary>
    [LoggerMessage(EventName = "certificate_expiry",
        Message = "Certificate {state}: {role} {usage} {path} {subject}, not after {not_after} ({days_remaining} days).")]
    internal static partial void Expiry(this ILogger logger, LogLevel level, string role, string usage, string path, string subject, string not_after, int days_remaining, string state);
}

internal static partial class CertificateFileLog
{
    [LoggerMessage(EventName = "certificate_expiry", Level = LogLevel.Error, Message = "Certificate {state}: {role} {usage} {path}: {error}.")]
    internal static partial void Unreadable(this ILogger logger, string role, string usage, string path, string error, string state = "unreadable");
}
