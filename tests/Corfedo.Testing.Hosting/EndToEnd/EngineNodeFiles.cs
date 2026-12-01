using Corfedo.Contracts.Execution;
using Corfedo.Host.Composition;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Containers;
using Corfedo.Testing.Transport;

namespace Corfedo.Testing.Hosting.EndToEnd;

/// <summary>
/// The identity files of an engine container, mounted at <c>/etc/corfedo</c>: its workload certificate <c>identity.crt</c> and key
/// <c>identity.key</c> from the test CA, and the trust bundle <c>trust.crt</c>; and the <c>CORFEDO_*</c> variables the container reads
/// its configuration from, with the platform caller IDs among them.
/// </summary>
public static class EngineNodeFiles
{
    public const string Certificate = "/etc/corfedo/identity.crt", Key = "/etc/corfedo/identity.key", Trust = "/etc/corfedo/trust.crt";

    /// <summary>
    /// Writes the files of <paramref name="nodeId"/> with <paramref name="role"/> (<c>search</c> or <c>indexer</c>) into
    /// <paramref name="directory"/> and shares the directory with the container, files written there before included.
    /// </summary>
    public static async Task WriteAsync(string directory, TestCertificates certificates, string role, string nodeId, string trustBundle)
    {
        using var certificate = certificates.IssueEngine(role, nodeId);
        TestCertificates.WritePem(certificate, Path.Combine(directory, "identity.crt"), Path.Combine(directory, "identity.key"));
        await File.WriteAllTextAsync(Path.Combine(directory, "trust.crt"), trustBundle);
        ContainerWorkspace.ShareReadOnly(directory);
    }

    /// <summary>
    /// The SPIFFE IDs of the declared profiles that run <paramref name="role"/> in the test trust domain, as <c>describe-engine-callers</c> writes them.
    /// </summary>
    public static string[] Callers(PlatformRole role) => [.. PlatformProfiles.Roles.Where(x => x.Value.Contains(role))
        .Select(x => SpiffeIds.Profile(TestCertificates.TrustDomain, x.Key)).Order(StringComparer.Ordinal)];

    /// <summary>
    /// The variables of either role (<c>search</c> or <c>indexer</c>): Control at <paramref name="control"/>, the identity files, the
    /// Control IDs the node accepts, its runtime directory under <c>/var/lib/corfedo</c>, one-second heartbeats and retries, and the
    /// <c>shared</c> storage backend in the directory mounted at <c>/artifacts</c>.
    /// </summary>
    public static Dictionary<string, string> Variables(string role, Uri control) => new()
    {
        ["CORFEDO_PLATFORM_ENDPOINT"] = control.AbsoluteUri,
        ["CORFEDO_IDENTITY_CERTIFICATE"] = Certificate, ["CORFEDO_IDENTITY_KEY"] = Key, ["CORFEDO_TRUST_BUNDLE"] = Trust,
        ["CORFEDO_CONTROL_IDS"] = string.Join(',', Callers(PlatformRole.Control)),
        ["CORFEDO_DATA_DIR"] = "/var/lib/corfedo/" + role,
        ["CORFEDO_HEARTBEAT_MS"] = "1000", ["CORFEDO_RPC_TIMEOUT_MS"] = "15000", ["CORFEDO_RETRY_MS"] = "1000", ["CORFEDO_SHUTDOWN_MS"] = "10000",
        ["CORFEDO_STORAGE_BACKENDS"] = "shared", ["CORFEDO_STORAGE_SHARED_KIND"] = "local", ["CORFEDO_STORAGE_SHARED_ROOT"] = "/artifacts"
    };

    /// <summary>The variables of an indexer with one build slot that keeps at most <paramref name="maxPendingResults"/> attempts and undelivered results.</summary>
    public static Dictionary<string, string> IndexerVariables(Uri control, int maxPendingResults) => new(Variables("indexer", control))
    {
        ["CORFEDO_SLOTS"] = "1", ["CORFEDO_MAX_BUILD_MEMORY_BYTES"] = "2147483648", ["CORFEDO_RENEWAL_MS"] = "1000",
        ["CORFEDO_GIT_TIMEOUT_MS"] = "120000",
        ["CORFEDO_MAX_PENDING_RESULTS"] = maxPendingResults.ToString(System.Globalization.CultureInfo.InvariantCulture)
    };
}
