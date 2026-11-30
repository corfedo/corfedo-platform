using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;

namespace Corfedo.Runtime.Security;

/// <summary>
/// The SPIFFE IDs of workloads: <c>spiffe://&lt;trust domain&gt;/profile/&lt;profile&gt;</c> names a process by the profile it serves, and
/// <c>spiffe://&lt;trust domain&gt;/owner/&lt;owner&gt;</c> names the destination owner a workload token is for.
/// </summary>
public static class SpiffeIds
{
    private const string Scheme = "spiffe://";

    public static string Profile(string trustDomain, string profile) => $"{Scheme}{trustDomain}/profile/{profile}";

    public static string Owner(string trustDomain, PlatformRole owner) => $"{Scheme}{trustDomain}/owner/{PlatformRoles.Name(owner)}";

    /// <summary>Whether <paramref name="value"/> is a SPIFFE trust domain: lowercase letters, digits, dots, hyphens and underscores.</summary>
    public static bool IsTrustDomain(string? value) => value is { Length: > 0 and <= 255 }
        && value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-' or '_');

    /// <summary>The profile that <paramref name="id"/> names in <paramref name="trustDomain"/>, or the reason it names none.</summary>
    public static string? ProfileOf(string id, string trustDomain, out string? problem)
    {
        problem = null;
        if (!id.StartsWith(Scheme, StringComparison.Ordinal))
        {
            problem = "is not a SPIFFE ID";
            return null;
        }

        var rest = id[Scheme.Length..];
        var slash = rest.IndexOf('/');
        var domain = slash < 0 ? rest : rest[..slash];
        if (!IsTrustDomain(domain))
        {
            problem = "is not a SPIFFE ID";
            return null;
        }

        if (domain != trustDomain)
        {
            problem = $"names trust domain {domain}, not {trustDomain}";
            return null;
        }

        const string prefix = "/profile/";
        var path = slash < 0 ? "" : rest[slash..];
        var profile = path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : "";
        if (profile.Length == 0 || profile is "." or ".."
            || !profile.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '-' or '_'))
        {
            problem = "is not of the form /profile/<name>";
            return null;
        }

        return profile;
    }
}

/// <summary>
/// The X.509-SVID rules of workload certificates: exactly one URI SAN with the process's SPIFFE ID, and the leaf rules (basic constraints
/// <c>CA:FALSE</c>; key usage with <c>digitalSignature</c> and without <c>keyCertSign</c> and <c>cRLSign</c>; extended key usage, when
/// present, with both TLS server and client authentication). Chain building does not enforce these, so every check of a workload
/// certificate applies them.
/// </summary>
public static class WorkloadCertificates
{
    public const string ClientAuthentication = "1.3.6.1.5.5.7.3.2", ServerAuthentication = "1.3.6.1.5.5.7.3.1";
    private const string SubjectAlternativeName = "2.5.29.17";

    /// <summary>The leaf rule <paramref name="certificate"/> breaks, or null.</summary>
    public static string? LeafProblem(X509Certificate2 certificate)
    {
        if (certificate.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault() is { CertificateAuthority: true })
            return "is a CA certificate";
        if (certificate.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault() is not { } usage
            || !usage.KeyUsages.HasFlag(X509KeyUsageFlags.DigitalSignature))
            return "lacks the digitalSignature key usage";
        if ((usage.KeyUsages & (X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign)) != 0)
            return "has the keyCertSign or cRLSign key usage";
        if (certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault() is { } extended)
        {
            var usages = extended.EnhancedKeyUsages.Cast<Oid>().Select(oid => oid.Value).ToHashSet();
            if (!usages.Contains(ServerAuthentication) || !usages.Contains(ClientAuthentication))
                return "lacks TLS server or client authentication in its extended key usage";
        }

        return null;
    }

    /// <summary>The URI names of the certificate's subject alternative name extension.</summary>
    public static IReadOnlyList<string> UriNames(X509Certificate2 certificate)
    {
        var names = new List<string>();
        foreach (var extension in certificate.Extensions)
        {
            if (extension.Oid?.Value != SubjectAlternativeName) continue;
            var reader = new AsnReader(extension.RawData, AsnEncodingRules.DER).ReadSequence();
            while (reader.HasData)
            {
                var tag = reader.PeekTag();
                if (tag.TagClass == TagClass.ContextSpecific && tag.TagValue == 6)
                    names.Add(reader.ReadCharacterString(UniversalTagNumber.IA5String, new Asn1Tag(TagClass.ContextSpecific, 6)));
                else reader.ReadEncodedValue();
            }
        }

        return names;
    }

    /// <summary>
    /// The profile the single SPIFFE ID of <paramref name="certificate"/> names in <paramref name="trustDomain"/>, after the leaf rules, or null
    /// with the reason.
    /// </summary>
    public static string? Profile(X509Certificate2 certificate, string trustDomain, out string? problem)
    {
        problem = LeafProblem(certificate);
        if (problem is not null) return null;
        IReadOnlyList<string> names;
        try
        {
            names = UriNames(certificate);
        }
        catch (AsnContentException)
        {
            problem = "has a malformed subject alternative name";
            return null;
        }

        if (names.Count != 1)
        {
            problem = names.Count == 0 ? "has no URI name" : "has several URI names";
            return null;
        }

        var profile = SpiffeIds.ProfileOf(names[0], trustDomain, out var idProblem);
        if (profile is null) problem = $"URI name {names[0]} {idProblem}";
        return profile;
    }

    /// <summary>
    /// Whether <paramref name="certificate"/> chains to one of <paramref name="authorities"/> for <paramref name="usage"/>, through
    /// <paramref name="intermediates"/>, at <paramref name="at"/> or whatever its validity period when null. Certificates outside
    /// <paramref name="authorities"/> are never trust anchors.
    /// </summary>
    public static bool Chains(X509Certificate2Collection authorities, X509Certificate2 certificate, IEnumerable<X509Certificate2> intermediates,
        string usage, DateTimeOffset? at)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(authorities);
        chain.ChainPolicy.ExtraStore.AddRange(intermediates.ToArray());
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(usage));
        if (at is { } time) chain.ChainPolicy.VerificationTime = time.UtcDateTime;
        else chain.ChainPolicy.VerificationFlags = X509VerificationFlags.IgnoreNotTimeValid;
        try
        {
            return chain.Build(certificate);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
