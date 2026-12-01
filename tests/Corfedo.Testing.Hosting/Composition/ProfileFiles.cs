using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Corfedo.Host.Composition;
using Corfedo.Identity.OAuth.Keys;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Transport;

namespace Corfedo.Testing.Hosting.Composition;

/// <summary>
/// The files a serving profile reads, in a temporary directory deleted on disposal: the product secret key (<c>secrets/</c>), the OAuth key set
/// and its public verification set, the test CA (<c>root.crt</c>), the CA bundle of workload certificates, one workload certificate per declared
/// profile (<c>workload-&lt;profile&gt;.crt</c> and <c>.key</c>) with its SPIFFE ID in <see cref="TestCertificates.TrustDomain"/>, valid for
/// <c>localhost</c>, and <c>engine.crt</c> and <c>engine.key</c>, a server certificate under the test CA, valid for <c>localhost</c>, for test
/// listeners. A process's disk storage root is its database's (<see cref="Corfedo.Testing.Postgres.PostgresDatabase.StorageRoot"/>).
/// </summary>
public sealed class ProfileFiles : IDisposable
{
    // The workload certificates of the shared test CA, issued once per profile.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Certificate, string Key)> ProfileCertificates = new();
    // RSA key generation costs about 150 ms per key, so the default OAuth signing and encryption keys are generated once per test process.
    // Tests of distinct or rotated keys pass their own key set.
    private static readonly Lazy<string> DefaultKeySet = new(() =>
        OAuthKeyFiles.Set(OAuthKeyFiles.Signing("signing"), OAuthKeyFiles.Encryption("encryption")));

    /// <summary>
    /// Writes the files, with <paramref name="keySet"/> (a JWK Set with private keys) as the OAuth key set, or the process's default keys, and a server
    /// certificate valid for <c>localhost</c> and <paramref name="serverDnsName"/>.
    /// </summary>
    public ProfileFiles(string? keySet = null, string? serverDnsName = null)
    {
        Directory = System.IO.Directory.CreateTempSubdirectory("corfedo-profile-").FullName;
        Write(Directory, keySet, serverDnsName);
    }

    public string Directory { get; }

    /// <summary>The workload root, which issued the server certificate.</summary>
    public string RootCertificate => File.ReadAllText(Path.Combine(Directory, "root.crt"));

    /// <summary>The server certificate (<c>engine.crt</c>) and its key (<c>engine.key</c>), for a listener a setting names by file.</summary>
    public string ServerCertificate => Path.Combine(Directory, "engine.crt");
    public string ServerKey => Path.Combine(Directory, "engine.key");

    /// <summary>The server certificate with its key, for a test server of its own.</summary>
    public X509Certificate2 ServerCertificateWithKey() => X509Certificate2.CreateFromPemFile(ServerCertificate, ServerKey);

    /// <summary>The product secret keys' directory, whose active key is <c>host-v1</c>.</summary>
    public string Secrets => Path.Combine(Directory, "secrets");

    /// <summary>
    /// The configuration values that name these files. The workload certificate depends on the served profile, so a profile host adds
    /// <see cref="Identity"/> of its profile.
    /// </summary>
    public IReadOnlyDictionary<string, string?> Configuration() => new Dictionary<string, string?>
    {
        ["Secrets:KeyDirectory"] = Secrets,
        ["Identity:OAuth:KeySetFile"] = Path.Combine(Directory, "oauth.json"),
        ["Identity:OAuth:VerificationKeySetFile"] = Path.Combine(Directory, "oauth-public.json"),
        [WorkloadSettingKeys.TrustDomain] = TestCertificates.TrustDomain, [WorkloadSettingKeys.CertificateAuthorities] = Path.Combine(Directory, "root.crt")
    };

    /// <summary>The workload certificate and key of <paramref name="profile"/> in <paramref name="directory"/>.</summary>
    public static IReadOnlyDictionary<string, string?> Identity(string directory, string profile) => new Dictionary<string, string?>
    {
        [WorkloadSettingKeys.Certificate] = Path.Combine(directory, $"workload-{profile}.crt"),
        [WorkloadSettingKeys.Key] = Path.Combine(directory, $"workload-{profile}.key")
    };

    /// <summary>The workload certificate and key of <paramref name="profile"/>.</summary>
    public IReadOnlyDictionary<string, string?> Identity(string profile) => Identity(Directory, profile);

    /// <summary>
    /// The values with which a process of another profile's files calls owners that read these files as the single-role profile of
    /// <paramref name="caller"/>: the trust domain, these files' CA bundle and that profile's workload certificate.
    /// </summary>
    public Dictionary<string, string?> CallerIdentity(Corfedo.Contracts.Execution.PlatformRole caller) => new(Identity(Corfedo.Runtime.Execution.PlatformRoles.Name(caller)))
    {
        [WorkloadSettingKeys.TrustDomain] = TestCertificates.TrustDomain, [WorkloadSettingKeys.CertificateAuthorities] = Path.Combine(Directory, "root.crt")
    };

    /// <summary>The workload identity of <paramref name="profile"/>, its certificate with its key.</summary>
    public WorkloadIdentity WorkloadIdentity(string profile) => new(X509Certificate2.CreateFromPemFile(Path.Combine(Directory, $"workload-{profile}.crt"),
        Path.Combine(Directory, $"workload-{profile}.key")), [], TestCertificates.TrustDomain, profile);

    /// <summary>The workload credentials a process of <paramref name="profile"/> loads from these files.</summary>
    public WorkloadCredentials Credentials(string profile) => new(new()
    {
        TrustDomain = TestCertificates.TrustDomain, CertificateAuthorities = Path.Combine(Directory, "root.crt"),
        Certificate = Path.Combine(Directory, $"workload-{profile}.crt"), Key = Path.Combine(Directory, $"workload-{profile}.key"), ServedProfile = profile
    }, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkloadCredentials>.Instance);

    /// <summary>The workload identity of the single-role profile of <paramref name="role"/>.</summary>
    public WorkloadIdentity WorkloadIdentity(Corfedo.Contracts.Execution.PlatformRole role) => WorkloadIdentity(Corfedo.Runtime.Execution.PlatformRoles.Name(role));

    /// <summary>Writes the files into <paramref name="directory"/>.</summary>
    public static void Write(string directory, string? keySet = null, string? serverDnsName = null)
    {
        var secrets = System.IO.Directory.CreateDirectory(Path.Combine(directory, "secrets")).FullName;
        File.WriteAllBytes(Path.Combine(secrets, "host-v1.key"), RandomNumberGenerator.GetBytes(32));
        File.WriteAllText(Path.Combine(secrets, "active-key"), "host-v1\n");
        var keys = OAuthKeyFiles.Write(directory, "oauth.json", keySet ?? DefaultKeySet.Value);
        File.WriteAllText(Path.Combine(directory, "oauth-public.json"), OAuthKeys.PublicSet(File.ReadAllText(keys)));
        using var certificates = new TestCertificates();
        using var engine = serverDnsName is null ? certificates.Issue("control", server: true, additionalDnsName: "localhost")
            : certificates.Issue("localhost", server: true, additionalDnsName: serverDnsName);
        // Each profile's process presents its own workload certificate; its SPIFFE ID names the profile.
        foreach (var profile in PlatformProfiles.Declared)
        {
            var (certificate, key) = ProfileCertificates.GetOrAdd(profile.Name, name =>
            {
                using var workload = certificates.IssueProfile(name);
                using var signer = workload.GetECDsaPrivateKey()!;
                return (workload.ExportCertificatePem(), signer.ExportPkcs8PrivateKeyPem());
            });
            File.WriteAllText(Path.Combine(directory, $"workload-{profile.Name}.crt"), certificate);
            File.WriteAllText(Path.Combine(directory, $"workload-{profile.Name}.key"), key);
        }
        File.WriteAllText(Path.Combine(directory, "root.crt"), certificates.Root.ExportCertificatePem());
        File.WriteAllText(Path.Combine(directory, "engine.crt"), engine.ExportCertificatePem());
        File.WriteAllText(Path.Combine(directory, "engine.key"), engine.GetRSAPrivateKey()!.ExportPkcs8PrivateKeyPem());
    }

    /// <summary>Adds a product secret key and makes it the active one, which the profile encrypts with.</summary>
    public void ActivateSecretKey(string id, byte[] key)
    {
        AddSecretKey(id, key);
        File.WriteAllText(Path.Combine(Secrets, "active-key"), id + "\n");
    }

    /// <summary>Adds a product secret key that the profile can decrypt with, beside the active one.</summary>
    public void AddSecretKey(string id, byte[] key) => File.WriteAllBytes(Path.Combine(Secrets, id + ".key"), key);

    public void Dispose() => System.IO.Directory.Delete(Directory, true);
}
