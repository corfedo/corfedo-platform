using Corfedo.Host.Commands;
using Corfedo.Host.Composition;
using Corfedo.Troupe.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Host.Tests.Fixtures;

/// <summary>The declared serving profiles composed with their declared configuration and the key, secret and certificate files they read.</summary>
internal static class ServingProfiles
{
    /// <summary>Composes, builds and maps every declared profile in a temporary directory, which is deleted afterwards.</summary>
    public static async Task<ProfileVerificationResult> VerifyAsync(CancellationToken cancellationToken)
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "corfedo-profiles-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            WriteFiles(directory);
            return await CompositionVerifier.VerifyProfilesAsync<PlatformComposition>(profile =>
            {
                var builder = Builder(directory, profile.Name);
                PlatformHost.Configure(builder, profile.Name);
                return builder;
            }, cancellationToken: cancellationToken);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// Writes the files the profiles read into <paramref name="directory"/>: the product secret key, the OAuth key sets, the test CA, a workload
    /// certificate per profile, and <c>engine.crt</c> and <c>engine.key</c>, a server certificate under the test CA that the engine listener serves.
    /// </summary>
    public static void WriteFiles(string directory) => Corfedo.Testing.Hosting.Composition.ProfileFiles.Write(directory);

    /// <summary>
    /// A production builder with the configuration <paramref name="profile"/> declares, reading its files from <paramref name="directory"/>: the
    /// values below whose keys lie in a section the profile's composition reads, its listeners included.
    /// </summary>
    public static WebApplicationBuilder Builder(string directory, string profile)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = Environments.Production,
            ApplicationName = typeof(PlatformHost).Assembly.GetName().Name });
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Corfedo"] = "Host=localhost;Database=corfedo;Username=runtime",
            ["ConnectionStrings:Authentication"] = "Host=localhost;Database=corfedo;Username=authentication",
            ["Secrets:KeyDirectory"] = Path.Combine(directory, "secrets"),
            ["Hosting:Mode"] = "SingleTenant", ["Hosting:PublicOrigin"] = "https://localhost/", ["Invocation:MaximumUnaryLifetime"] = "00:02:10",
            ["Identity:OAuth:KeySetFile"] = Path.Combine(directory, "oauth.json"),
            ["Identity:OAuth:VerificationKeySetFile"] = Path.Combine(directory, "oauth-public.json"),
            ["Storage:Disk:Root"] = Path.Combine(directory, "artifacts"),
            ["Workload:Addresses:gateway"] = "https://gateway.invalid:8443", ["Workload:Addresses:ai-api"] = "https://ai-api.invalid:8443",
            ["Workload:Addresses:ai-scripts"] = "https://ai-scripts.invalid:8443",
            ["Workload:TrustDomain"] = Corfedo.Testing.Transport.TestCertificates.TrustDomain, ["Workload:CertificateAuthorities"] = Path.Combine(directory, "root.crt"),
            ["Kestrel:Endpoints:public:Url"] = "http://127.0.0.1:0",
            ["Kestrel:Endpoints:internal:Url"] = "https://127.0.0.1:0",
            ["Kestrel:Endpoints:engine:Url"] = "https://127.0.0.1:0"
        };
        foreach (var (key, value) in Corfedo.Testing.Hosting.Composition.ProfileFiles.Identity(directory, profile)) values[key] = value;
        var sections = DescribeConfigurationCommand.Unconfigured(profile).Select(read => read.Section).ToHashSet(StringComparer.Ordinal);
        var configuration = values.Where(value => sections.Any(section => value.Key == section || value.Key.StartsWith(section + ":", StringComparison.Ordinal)));
        // A source, not indexer writes: composition replaces the environment source, which rebuilds the providers.
        builder.Configuration.AddInMemoryCollection(configuration);
        return builder;
    }
}
