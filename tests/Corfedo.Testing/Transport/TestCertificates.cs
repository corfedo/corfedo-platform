using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Corfedo.Testing.Transport;

public sealed class TestCertificates : IDisposable
{
    private static readonly Lazy<TestCertificates> Shared = new(() => new(freshAuthority: true));
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Name, bool Server, string? AdditionalDnsName), X509Certificate2> Issued = new();
    private readonly bool _shared;
    public X509Certificate2 Root { get; }
    public X509Certificate2 Server { get; }
    public X509Certificate2 Client { get; }
    /// <summary>Default key material is immutable; trust-separation tests request a fresh authority.</summary>
    public TestCertificates(bool freshAuthority = false, string? serverDnsName = null)
    {
        if (!freshAuthority && serverDnsName is null)
        {
            // Each fixture owns disposable certificate handles, so one host cannot dispose another host's certificates.
            var material = Shared.Value;
            Root = new X509Certificate2(material.Root);
            Server = new X509Certificate2(material.Server);
            Client = new X509Certificate2(material.Client);
            _shared = true;
            return;
        }
        using var rootKey = RSA.Create(2048);
        var request = new CertificateRequest("CN=Corfedo Test CA", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        // Valid from an hour ago, so tests of a process clock behind the real one still chain.
        Root = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(1));
        Server = Issue("localhost", true, serverDnsName ?? "*." + WorkspaceHostRouting.BaseDomain);
        Client = Issue("test-ingress", false);
    }
    public X509Certificate2 Issue(string name, bool server, string? additionalDnsName = null)
    {
        // RSA key generation costs about 150 ms; certificates from the shared authority are issued once per name and copied.
        if (_shared) return new X509Certificate2(Issued.GetOrAdd((name, server, additionalDnsName),
            key => Shared.Value.IssueNew(key.Name, key.Server, key.AdditionalDnsName)));
        return IssueNew(name, server, additionalDnsName);
    }
    private X509Certificate2 IssueNew(string name, bool server, string? additionalDnsName)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new(server ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2") }, true));
        var san = new SubjectAlternativeNameBuilder(); san.AddDnsName(name);
        if (additionalDnsName is not null) san.AddDnsName(additionalDnsName);
        request.CertificateExtensions.Add(san.Build());
        using var certificate = request.Create(Root, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(12), RandomNumberGenerator.GetBytes(16));
        return certificate.CopyWithPrivateKey(key);
    }
    /// <summary>A certificate for both TLS server and client authentication, valid for the DNS names, localhost and 127.0.0.1.</summary>
    public X509Certificate2 IssueWorkload(string name, params string[] dnsNames)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1"), new("1.3.6.1.5.5.7.3.2") }, true));
        var san = new SubjectAlternativeNameBuilder();
        foreach (var dnsName in dnsNames.Append(name).Append("localhost").Distinct()) san.AddDnsName(dnsName);
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        using var certificate = request.Create(Root, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(12), RandomNumberGenerator.GetBytes(16));
        return certificate.CopyWithPrivateKey(key);
    }

    /// <summary>The trust domain of the test workload certificates.</summary>
    public const string TrustDomain = "corfedo.test";

    /// <summary>
    /// A workload certificate (X.509-SVID) for <paramref name="profile"/>: a P-256 key, the URI name <c>spiffe://corfedo.test/profile/&lt;profile&gt;</c>,
    /// DNS names <c>localhost</c> and <paramref name="dnsNames"/> and the loopback address, <c>CA:FALSE</c>, <c>digitalSignature</c>, and TLS
    /// server and client authentication, valid for twelve hours. The options break one rule each for tests of the leaf checks: other URI names,
    /// a CA certificate, other key and extended key usages (null omits the extension), an RSA key, another validity period or another issuer.
    /// </summary>
    public X509Certificate2 IssueProfile(string profile, string trustDomain = TrustDomain, string[]? uris = null, bool certificateAuthority = false,
        X509KeyUsageFlags keyUsage = X509KeyUsageFlags.DigitalSignature, string[]? extendedUsages = null, bool omitExtendedUsages = false,
        bool rsa = false, DateTimeOffset? notBefore = null, DateTimeOffset? notAfter = null, X509Certificate2? issuer = null, params string[] dnsNames)
    {
        if (_shared && issuer is null) issuer = Shared.Value.Root;
        using AsymmetricAlgorithm key = rsa ? RSA.Create(2048) : ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = key is RSA rsaKey ? new CertificateRequest($"CN={profile}", rsaKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            : new CertificateRequest($"CN={profile}", (ECDsa)key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(keyUsage, true));
        if (!omitExtendedUsages)
        {
            var usages = new OidCollection();
            foreach (var usage in extendedUsages ?? [Corfedo.Runtime.Security.WorkloadCertificates.ServerAuthentication, Corfedo.Runtime.Security.WorkloadCertificates.ClientAuthentication])
                usages.Add(new Oid(usage));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usages, true));
        }
        var san = new SubjectAlternativeNameBuilder();
        foreach (var uri in uris ?? [$"spiffe://{trustDomain}/profile/{profile}"]) san.AddUri(new Uri(uri));
        foreach (var dnsName in dnsNames.Append("localhost").Distinct()) san.AddDnsName(dnsName);
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var signer = issuer ?? Root;
        var from = notBefore ?? DateTimeOffset.UtcNow.AddMinutes(-1);
        var until = notAfter ?? DateTimeOffset.UtcNow.AddHours(12);
        if (until > signer.NotAfter) until = signer.NotAfter;
        using var certificate = Sign(request, signer, from, until);
        return key is RSA r ? certificate.CopyWithPrivateKey(r) : certificate.CopyWithPrivateKey((ECDsa)key);
    }

    /// <summary>
    /// An engine node's workload certificate: <see cref="IssueProfile"/> with the URI name
    /// <c>spiffe://&lt;trust domain&gt;/engine/&lt;role&gt;/&lt;node ID&gt;</c> instead of a profile ID.
    /// </summary>
    public X509Certificate2 IssueEngine(string role, string nodeId, string trustDomain = TrustDomain, DateTimeOffset? notBefore = null,
        DateTimeOffset? notAfter = null, X509Certificate2? issuer = null, string[]? extendedUsages = null) =>
        IssueProfile(nodeId, uris: [$"spiffe://{trustDomain}/engine/{role}/{nodeId}"], notBefore: notBefore, notAfter: notAfter, issuer: issuer,
            extendedUsages: extendedUsages);

    /// <summary>An intermediate CA under the root, with its key, for workload certificates issued through it.</summary>
    public X509Certificate2 IssueIntermediate(string name = "Corfedo Test Intermediate CA")
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var signer = _shared ? Shared.Value.Root : Root;
        using var certificate = Sign(request, signer, DateTimeOffset.UtcNow.AddMinutes(-1), signer.NotAfter);
        return certificate.CopyWithPrivateKey(key);
    }

    // Signs with the issuer's key, whose algorithm may differ from the request's.
    private static X509Certificate2 Sign(CertificateRequest request, X509Certificate2 issuer, DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        using var ec = issuer.GetECDsaPrivateKey();
        using var rsa = ec is null ? issuer.GetRSAPrivateKey() : null;
        var generator = ec is not null ? X509SignatureGenerator.CreateForECDsa(ec) : X509SignatureGenerator.CreateForRSA(rsa!, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(issuer, includeKeyIdentifier: false, includeIssuerAndSerial: true));
        return request.Create(issuer.SubjectName, generator, notBefore, notAfter, RandomNumberGenerator.GetBytes(16));
    }

    /// <summary>Writes <paramref name="certificate"/>, followed by <paramref name="intermediates"/>, and its private key as PEM files.</summary>
    public static void WritePem(X509Certificate2 certificate, string certificatePath, string keyPath, params X509Certificate2[] intermediates)
    {
        File.WriteAllText(certificatePath, string.Concat(intermediates.Prepend(certificate).Select(item => item.ExportCertificatePem() + "\n")));
        AsymmetricAlgorithm key = (AsymmetricAlgorithm?)certificate.GetECDsaPrivateKey() ?? certificate.GetRSAPrivateKey()!;
        using (key) File.WriteAllText(keyPath, key.ExportPkcs8PrivateKeyPem());
    }

    public HttpClientHandler HttpHandler(CookieContainer? cookies = null) => TrustedHttpHandler(Root, cookies);
    public static HttpClientHandler TrustedHttpHandler(X509Certificate2 root, CookieContainer? cookies = null) => new()
    {
        AllowAutoRedirect = false,
        CookieContainer = cookies ?? new CookieContainer(),
        ServerCertificateCustomValidationCallback = (_, certificate, _, errors) => Trusts(root, certificate, errors)
    };

    /// <summary>Whether a TLS server presented a certificate for the requested name that chains to <paramref name="root"/>.</summary>
    public static bool Trusts(X509Certificate2 root, X509Certificate? certificate, SslPolicyErrors errors)
    {
        if (certificate is null || errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch)) return false;
        using var presented = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        return chain.Build(presented);
    }
    public void Dispose() { Client.Dispose(); Server.Dispose(); Root.Dispose(); }
}
