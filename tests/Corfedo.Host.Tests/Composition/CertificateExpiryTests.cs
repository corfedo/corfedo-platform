using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Corfedo.Host.Process;
using Corfedo.Host.Composition;
using Corfedo.Runtime.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Corfedo.Host.Tests.Composition;

public sealed class CertificateExpiryTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("corfedo-certificate-expiry-").FullName;
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    public void Dispose() => Directory.Delete(_directory, true);

    private string Write(string name, params X509Certificate2[] certificates)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, string.Concat(certificates.Select(x => x.ExportCertificatePem() + "\n")));
        foreach (var certificate in certificates) certificate.Dispose();
        return path;
    }

    private static X509Certificate2 Certificate(string name, DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256).CreateSelfSigned(notBefore, notAfter);
    }

    [Fact]
    public void Expired_and_not_yet_valid_certificates_fail_and_near_expiry_warns_with_the_shared_event()
    {
        var served = Write("served.crt", Certificate("served", Now.AddDays(-1), Now.AddDays(365)));
        var trust = Write("trust.crt",
            Certificate("near", Now.AddDays(-355), Now.AddDays(10).AddHours(1)),
            Certificate("expired", new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), new(2021, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            Certificate("future", Now.AddDays(1), Now.AddDays(30)));
        var logger = new Events();

        var failures = CertificateExpiry.Check("web,control", [new() { Usage = "served", Path = served }, new() { Usage = "trusted", Path = trust }], Now, logger);

        Assert.Equal([("trusted", trust, "CN=expired", "expired"), ("trusted", trust, "CN=future", "not_yet_valid")],
            failures.Select(x => (x.Usage, x.Path, x.Subject, x.Problem)));
        Assert.Equal(new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero), failures[0].NotAfter);
        Assert.True(failures[0].DaysRemaining < -365);
        Assert.All(logger.Entries, entry => Assert.Equal("certificate_expiry", entry.Event.Name));
        var near = logger.Entries.Single(x => (string?)x.State["subject"] == "CN=near");
        Assert.Equal(LogLevel.Warning, near.Level);
        Assert.Equal(10, near.State["days_remaining"]);
        Assert.Equal("expires_soon", near.State["state"]);
        Assert.Equal("web,control", near.State["role"]);
        foreach (var field in new[] { "role", "usage", "path", "subject", "not_after", "days_remaining", "state" })
            Assert.True(near.State.ContainsKey(field), field);
        Assert.Equal(LogLevel.Error, logger.Entries.Single(x => (string?)x.State["subject"] == "CN=expired").Level);
        Assert.Equal("2021-01-01T00:00:00Z", logger.Entries.Single(x => (string?)x.State["subject"] == "CN=expired").State["not_after"]);
        Assert.Equal(LogLevel.Error, logger.Entries.Single(x => (string?)x.State["subject"] == "CN=future").Level);
        Assert.Equal(LogLevel.Debug, logger.Entries.Single(x => (string?)x.State["subject"] == "CN=served").Level);
    }

    /// <summary>
    /// The warning window is one fifth of the lifetime and at most 30 days. Each case is a certificate of
    /// <paramref name="lifetimeHours"/> with <paramref name="remainingMinutes"/> left before it expires.
    /// </summary>
    [Theory]
    [InlineData(365 * 24, 30 * 24 * 60, "valid")]
    [InlineData(365 * 24, 30 * 24 * 60 - 1, "expires_soon")]
    [InlineData(90 * 24, 18 * 24 * 60, "valid")]
    [InlineData(90 * 24, 18 * 24 * 60 - 1, "expires_soon")]
    [InlineData(24, 8 * 60, "valid")]
    [InlineData(24, 4 * 60 + 48, "valid")]
    [InlineData(24, 4 * 60 + 47, "expires_soon")]
    public void A_certificate_warns_within_a_fifth_of_its_lifetime_and_at_most_30_days_before_expiry(int lifetimeHours, int remainingMinutes, string state)
    {
        var notAfter = new DateTimeOffset(2030, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var file = Write("workload.crt", Certificate("workload", notAfter.AddHours(-lifetimeHours), notAfter));
        var logger = new Events();

        var failures = CertificateExpiry.Check("gateway", [new() { Usage = "served", Path = file }], notAfter.AddMinutes(-remainingMinutes), logger);

        Assert.Empty(failures);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal((state == "valid" ? LogLevel.Debug : LogLevel.Warning, state), (entry.Level, (string?)entry.State["state"]));
        Assert.Equal(remainingMinutes / (24 * 60), entry.State["days_remaining"]);
    }

    [Fact]
    public void The_warning_window_is_a_fifth_of_the_lifetime_and_at_most_30_days()
    {
        Assert.Equal(TimeSpan.FromDays(30), CertificateExpiry.WarningWindow(TimeSpan.FromDays(365)));
        Assert.Equal(TimeSpan.FromDays(30), CertificateExpiry.WarningWindow(TimeSpan.FromDays(150)));
        Assert.Equal(TimeSpan.FromDays(18), CertificateExpiry.WarningWindow(TimeSpan.FromDays(90)));
        Assert.Equal(new TimeSpan(4, 48, 0), CertificateExpiry.WarningWindow(TimeSpan.FromHours(24)));
    }

    [Fact]
    public void Missing_and_empty_certificate_files_fail_readiness()
    {
        var empty = Path.Combine(_directory, "empty.crt");
        File.WriteAllText(empty, "");
        var logger = new Events();
        var failures = CertificateExpiry.Check("worker", [new() { Usage = "trusted", Path = Path.Combine(_directory, "missing.crt") }, new() { Usage = "trusted", Path = empty }], Now, logger);
        Assert.Equal(["unreadable", "unreadable"], failures.Select(x => x.Problem));
        Assert.All(logger.Entries, entry => Assert.Equal((LogLevel.Error, "unreadable"), (entry.Level, (string?)entry.State["state"])));
    }

    [Fact]
    public void Registered_files_with_a_configured_path_are_watched_once_per_usage_and_path()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Workload:Certificate"] = "workload.crt", ["Workload:CertificateAuthorities"] = "ca.crt"
        }).Build();
        var files = CertificateExpiry.Registered([
            new() { Usage = CertificateFile.Served, Key = "Workload:Certificate" },
            new() { Usage = CertificateFile.Trusted, Key = "Workload:CertificateAuthorities" },
            new() { Usage = CertificateFile.Trusted, Key = "Workload:CertificateAuthorities" },
            new() { Usage = CertificateFile.Served, Key = "Browser:Https:Certificate" }], configuration);
        Assert.Equal([("served", "workload.crt"), ("trusted", "ca.crt")], files.Select(x => (x.Usage, x.Path)));
    }

    [Theory]
    [InlineData("gateway", "served Kestrel:Endpoints:public:Certificate:Path", "served Workload:Certificate", "presented Workload:Certificate",
        "trusted Workload:CertificateAuthorities")]
    [InlineData("control", "served Kestrel:Endpoints:public:Certificate:Path", "served Workload:Certificate",
        "trusted Workload:CertificateAuthorities")]
    [InlineData("web", "served Kestrel:Endpoints:public:Certificate:Path", "served Browser:Https:Certificate",
        "presented Workload:Certificate", "trusted Workload:CertificateAuthorities")]
    [InlineData("combined", "served Kestrel:Endpoints:public:Certificate:Path", "served Browser:Https:Certificate", "served Workload:Certificate",
        "presented Workload:Certificate", "trusted Workload:CertificateAuthorities")]
    public void The_components_that_load_certificates_register_them(string profile, params string[] expected)
    {
        var builder = ServingProfiles.Builder(Path.GetTempPath(), profile);
        PlatformHost.Configure(builder, profile);
        var registered = builder.Services.Where(d => d.ServiceType == typeof(CertificateFile)).Select(d => (CertificateFile)d.ImplementationInstance!)
            .Select(f => $"{f.Usage} {f.Key}").Distinct();
        Assert.Equal(expected.Order(StringComparer.Ordinal), registered.Order(StringComparer.Ordinal));
    }

    private sealed class Events : ILogger
    {
        public List<(LogLevel Level, EventId Event, Dictionary<string, object?> State)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, eventId, ((IEnumerable<KeyValuePair<string, object?>>)state!).ToDictionary()));
    }
}
