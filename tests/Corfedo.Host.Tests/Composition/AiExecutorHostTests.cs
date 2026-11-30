using System.Net;
using System.Security.Cryptography;
using Corfedo.Testing.Postgres;

namespace Corfedo.Host.Tests.Composition;

[Trait("Category", "Integration")]
public sealed class AiExecutorHostTests
{
    [Fact]
    public async Task The_ai_executor_role_alone_starts_with_the_product_secret_keys()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "corfedo-ai-executor-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            // The executor decrypts provider connection keys, so it loads the product secret keys.
            var secrets = Directory.CreateDirectory(Path.Combine(directory, "secrets")).FullName;
            File.WriteAllBytes(Path.Combine(secrets, "host-v1.key"), RandomNumberGenerator.GetBytes(32));
            File.WriteAllText(Path.Combine(secrets, "active-key"), "host-v1\n");
            using var certificates = new Corfedo.Testing.Transport.TestCertificates();
            using var workload = certificates.IssueProfile("ai-executor");
            var certificate = Path.Combine(directory, "workload.crt");
            var key = Path.Combine(directory, "workload.key");
            var root = Path.Combine(directory, "root.crt");
            Corfedo.Testing.Transport.TestCertificates.WritePem(workload, certificate, key);
            File.WriteAllText(root, certificates.Root.ExportCertificatePem());
            await using var host = HostProcess.Start(["serve", "--profile", "ai-executor"], new Dictionary<string, string>
            {
                ["CORFEDO_ConnectionStrings__Corfedo"] = await database.CreateRuntimeConnectionAsync(), ["CORFEDO_Secrets__KeyDirectory"] = secrets,
                ["CORFEDO_Workload__Addresses__gateway"] = "https://gateway.invalid:8443",
                ["CORFEDO_Workload__Addresses__ai-scripts"] = "https://ai-scripts.invalid:8443", ["CORFEDO_Workload__Certificate"] = certificate,
                ["CORFEDO_Workload__Key"] = key, ["CORFEDO_Workload__CertificateAuthorities"] = root,
                ["CORFEDO_Workload__TrustDomain"] = Corfedo.Testing.Transport.TestCertificates.TrustDomain,
                // Durations bind as time spans, including the lease Corfedo Work reads with the capacity while it is configured.
                ["CORFEDO_Ai__Execution__Lease"] = "00:01:30", ["CORFEDO_Ai__Execution__Capacity"] = "8"
            });
            using var client = new HttpClient { BaseAddress = await host.ListeningAsync(TimeSpan.FromSeconds(60)) };
            using var live = await client.GetAsync("/health/live", ct);
            Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
