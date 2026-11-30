using System.Formats.Asn1;
using System.Security.Cryptography.X509Certificates;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Runtime.Security;

namespace Corfedo.Features.Engine;

/// <summary>
/// An engine node's workload identity: the X.509-SVID <c>spiffe://&lt;trust domain&gt;/engine/&lt;search|indexer&gt;/&lt;node ID&gt;</c> under the
/// installation's workload CA. The certificate names the node's role and ID; engine IDs are never platform caller identities.
/// </summary>
public sealed record EngineIdentity
{
    public required EngineNodeRole Role { get; init; }
    public required string NodeId { get; init; }
    public required DateTimeOffset NotBefore { get; init; }
    public required DateTimeOffset NotAfter { get; init; }

    /// <summary>The SPIFFE ID of node <paramref name="nodeId"/> with <paramref name="role"/>.</summary>
    public static string Id(string trustDomain, EngineNodeRole role, string nodeId) => $"spiffe://{trustDomain}/engine/{Segment(role)}/{nodeId}";

    /// <summary>
    /// Whether <paramref name="nodeId"/> is a node ID: one SPIFFE ID path segment of 1 to 128 ASCII letters, digits, <c>.</c>, <c>-</c> and
    /// <c>_</c>, neither <c>.</c> nor <c>..</c>.
    /// </summary>
    public static bool ValidNodeId(string? nodeId) => nodeId is { Length: >= 1 and <= 128 } and not ("." or "..")
        && nodeId.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    /// <summary>
    /// The engine identity <paramref name="certificate"/> names in <paramref name="trustDomain"/>, after the X.509-SVID leaf rules, or null with
    /// the reason. The chain is checked separately.
    /// </summary>
    public static EngineIdentity? Of(X509Certificate2 certificate, string trustDomain, out string? problem)
    {
        problem = WorkloadCertificates.LeafProblem(certificate);
        if (problem is not null) return null;
        IReadOnlyList<string> names;
        try { names = WorkloadCertificates.UriNames(certificate); }
        catch (AsnContentException) { problem = "has a malformed subject alternative name"; return null; }
        if (names.Count != 1) { problem = names.Count == 0 ? "has no URI name" : "has several URI names"; return null; }
        var prefix = $"spiffe://{trustDomain}/engine/";
        if (!names[0].StartsWith(prefix, StringComparison.Ordinal)) { problem = $"URI name {names[0]} is not an engine ID in {trustDomain}"; return null; }
        var parts = names[0][prefix.Length..].Split('/');
        EngineNodeRole? role = parts[0] switch { "search" => EngineNodeRole.Search, "indexer" => EngineNodeRole.Indexer, _ => null };
        if (parts.Length != 2 || role is null || !ValidNodeId(parts[1]))
        { problem = $"URI name {names[0]} is not of the form /engine/<search|indexer>/<node ID>"; return null; }
        return new()
        {
            Role = role.Value, NodeId = parts[1],
            NotBefore = new DateTimeOffset(certificate.NotBefore.ToUniversalTime(), TimeSpan.Zero),
            NotAfter = new DateTimeOffset(certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero)
        };
    }

    /// <summary>
    /// The engine identity of a peer certificate that chains to <paramref name="credentials"/>' current CA bundle for <paramref name="usage"/>
    /// through <paramref name="intermediates"/> and is valid at <paramref name="now"/>, or null with the reason.
    /// </summary>
    public static EngineIdentity? Verify(WorkloadCredentials credentials, X509Certificate2 certificate, IEnumerable<X509Certificate2> intermediates,
        string usage, DateTimeOffset now, out string? problem)
    {
        if (!WorkloadCertificates.Chains(credentials.Trust.Authorities, certificate, intermediates, usage, now))
        {
            problem = "is not issued under the workload CA bundle or not valid now";
            return null;
        }
        return Of(certificate, credentials.TrustDomain, out problem);
    }

    private static string Segment(EngineNodeRole role) => role switch
    {
        EngineNodeRole.Search => "search",
        EngineNodeRole.Indexer => "indexer",
        _ => throw new ArgumentOutOfRangeException(nameof(role))
    };
}
