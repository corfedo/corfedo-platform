using System.Security.Cryptography.X509Certificates;
using Corfedo.Runtime.Security;
using Microsoft.AspNetCore.Builder;

namespace Corfedo.Testing.Transport;

/// <summary>
/// Controlled search node endpoints: HTTPS servers that present the engine identity <c>/engine/search/&lt;node ID&gt;</c> of the test CA and,
/// as a search node does for its Gateway IDs, require a client certificate with a platform profile ID under the same CA.
/// </summary>
public static class TestSearchNodes
{
    public static Task<HttpsTestServer> StartAsync(TestCertificates certificates, string nodeId, Action<WebApplicationBuilder> configure,
        Action<WebApplication> map, X509Certificate2? serverCertificate = null) =>
        HttpsTestServer.StartAsync(certificates, certificate => PlatformCaller(certificates.Root, certificate), configure, map,
            serverCertificate: serverCertificate ?? certificates.IssueEngine("search", nodeId));

    /// <summary>Whether <paramref name="certificate"/> is a platform workload certificate under <paramref name="root"/>.</summary>
    public static bool PlatformCaller(X509Certificate2 root, X509Certificate2 certificate) =>
        WorkloadCertificates.Chains([root], certificate, [], WorkloadCertificates.ClientAuthentication, DateTimeOffset.UtcNow)
        && WorkloadCertificates.Profile(certificate, TestCertificates.TrustDomain, out _) is not null;
}
