using System.Text.RegularExpressions;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Engine.Protocol.V1;

namespace Corfedo.Features.Engine;

/// <summary>
/// The engine wire versions, artifact formats and output revisions this process supports. Compatibility with an engine node rests on
/// these and on the versions the node advertises, never on its engine release.
/// </summary>
public static partial class EngineCompatibility
{
    public static readonly int[] SearchProtocolVersions = [1];
    public static readonly int[] IndexerProtocolVersions = [1];
    public static readonly int[] ArtifactFormats = [1];
    /// <summary>The artifact format every build targets: the newest supported one. Only indexers that selected it claim builds.</summary>
    public static int BuildArtifactFormat { get; } = ArtifactFormats.Max();
    /// <summary>
    /// The output revision of the pinned engine release (<c>CorfedoEngineRelease</c>), which builds target unless
    /// <c>Indexing:Builds:OutputRevision</c> selects another. It changes with the pin when the release's output changes.
    /// </summary>
    public const int OutputRevision = 2;
    /// <summary>
    /// The oldest output revision the pinned engine release's search nodes read. Builds of an older revision are not served: they are
    /// neither placed nor routed until their repositories are rebuilt. It changes with the pin when the release stops reading older
    /// output. Search nodes report the oldest revision they read at registration, and Control rejects a node that reports a newer one.
    /// </summary>
    public const int MinimumOutputRevision = 2;
    /// <summary>
    /// The supported protocol version by which a search node declares the module ranking rounds: the <c>ModuleStatistics</c> and
    /// <c>RankModules</c> calls and a <c>Search</c> that takes the ranking it is given. Registration still selects a version of
    /// <see cref="SearchProtocolVersions"/>; this one is only read from the node's list. A node without it ignores a supplied ranking.
    /// </summary>
    public const int RankingRoundsProtocolVersion = 2;
    /// <summary>Whether a search node with these supported protocol versions serves the module ranking rounds.</summary>
    public static bool ServesRankingRounds(IEnumerable<long> supportedProtocolVersions) => supportedProtocolVersions.Contains(RankingRoundsProtocolVersion);
    /// <summary>
    /// Validates a registration. Registration is the only place a node states its capabilities; placement and build claims admit work
    /// against the values stored from it.
    /// </summary>
    public static RegisterNodeResponse Evaluate(RegisterNodeRequest request)
    {
        var formats = request.SupportedArtifactFormats;
        if (string.IsNullOrEmpty(request.EngineRelease) || request.SupportedProtocolVersions.Count == 0 || formats.Count == 0
            || request.StorageBackends.Count == 0 || request.CapacityCase == RegisterNodeRequest.CapacityOneofCase.None
            || request.CapacityCase == RegisterNodeRequest.CapacityOneofCase.Search && request.Search.MinOutputRevision == 0)
            return Reject(RegistrationRejectionReason.MissingCapabilities);
        if (!ValidRelease(request.EngineRelease)
            || !ValidVersions(request.SupportedProtocolVersions) || !ValidVersions(formats)
            || request.StorageBackends.Count > 16 || !request.StorageBackends.All(b => BackendPattern().IsMatch(b))
            || request.StorageBackends.Distinct(StringComparer.Ordinal).Count() != request.StorageBackends.Count
            || !ValidZone(request.Zone) || request.Node is null || !EngineIdentity.ValidNodeId(request.Node.NodeId)
            || !EngineGuid.TryFromBytes(request.Node.Incarnation, out var incarnation) || incarnation == Guid.Empty)
            return Reject(RegistrationRejectionReason.InvalidCapabilities);
        var validRole = request.Role switch
        {
            NodeRole.Search => request.CapacityCase == RegisterNodeRequest.CapacityOneofCase.Search
                && request.Search.ManagedMemoryBytes > 0 && request.Search.MaxDiskBytes > 0
                && request.Search.MaxConcurrentLoads is > 0 and <= 64 && request.Search.MaxAssignments is > 0 and <= EngineLimits.MaxNodeAssignments
                && request.Search.MaxArtifactBytes > 0 && ValidEndpoint(request.AdvertisedEndpoint),
            NodeRole.Indexer => request.CapacityCase == RegisterNodeRequest.CapacityOneofCase.Indexer
                && request.Indexer.Slots is > 0 and <= 64 && request.Indexer.MaxBuildMemoryBytes > 0
                && (request.Indexer.CacheId.IsEmpty || EngineGuid.TryFromBytes(request.Indexer.CacheId, out _))
                && request.Indexer.OutputRevision <= int.MaxValue
                && request.AdvertisedEndpoint.Length == 0,
            _ => false
        };
        if (!validRole) return Reject(RegistrationRejectionReason.InvalidCapabilities);
        var protocol = Highest(request.Role == NodeRole.Indexer ? IndexerProtocolVersions : SearchProtocolVersions, request.SupportedProtocolVersions);
        if (protocol == 0) return Reject(RegistrationRejectionReason.UnsupportedProtocol);
        var format = Highest(ArtifactFormats, formats);
        if (format == 0) return Reject(RegistrationRejectionReason.UnsupportedArtifactFormat);
        // A search node that no longer reads output this platform still serves would refuse those builds.
        if (request.Role == NodeRole.Search && request.Search.MinOutputRevision > MinimumOutputRevision)
            return Reject(RegistrationRejectionReason.UnsupportedOutputRevision);
        return new() { Decision = LifecycleDecision.Accepted, HeartbeatIntervalMs = 5000,
            Selection = new() { ProtocolVersion = protocol, ArtifactFormat = format } };
    }
    /// <summary>A search node serves with its selected wire version and format, and reads every artifact's format.</summary>
    public static bool Serves(EngineNode node, IEnumerable<IndexArtifact> artifacts) => Searches(node)
        && artifacts.All(x => ArtifactFormats.Contains(x.FormatVersion) && node.SupportedArtifactFormats.Contains(x.FormatVersion));
    /// <summary>
    /// A search node can be placed the artifacts: it serves them, and their sizes and storage backends are within the capabilities it
    /// registered, so it never refuses its set for them.
    /// </summary>
    public static bool Loads(EngineNode node, IReadOnlyCollection<IndexArtifact> artifacts) => Serves(node, artifacts)
        && artifacts.All(x => x.SizeBytes <= node.MaximumArtifactBytes && node.StorageBackends.Contains(x.StorageBackend));
    public static bool Searches(EngineNode node) => SearchProtocolVersions.Contains(node.ProtocolVersion) && ArtifactFormats.Contains(node.ArtifactFormat);
    public static bool Indexes(EngineNode node) => IndexerProtocolVersions.Contains(node.ProtocolVersion) && ArtifactFormats.Contains(node.ArtifactFormat);
    private static uint Highest(int[] supported, IList<uint> advertised) => supported.Where(v => advertised.Contains((uint)v)).Select(v => (uint)v).DefaultIfEmpty().Max();
    public static bool ValidRelease(string value) => value is { Length: > 0 and <= 128 } && ReleasePattern().IsMatch(value);
    private static RegisterNodeResponse Reject(RegistrationRejectionReason reason) => new() { Decision = LifecycleDecision.Rejected, RejectionReason = reason };
    private static bool ValidVersions(IList<uint> values) => values.Count <= 16 && values.All(v => v > 0) && values.Distinct().Count() == values.Count;
    // Empty when the node reports no zone; placement spreads replicas across the zones nodes report.
    private static bool ValidZone(string value) => value.Length <= 64 && !value.Any(char.IsControl);
    // A Gateway dials the node's HTTPS root and accepts only the node's own engine identity there.
    private static bool ValidEndpoint(string value) => value.Length <= 2048 && Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == "https" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.AbsolutePath == "/";
    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,128}\z", RegexOptions.CultureInvariant)]
    private static partial Regex BackendPattern();
    [GeneratedRegex(@"\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*))*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex ReleasePattern();
}
