namespace Corfedo.Data.Entities.Fleet;

public enum EngineNodeRole { Search = 1, Indexer = 2 }
public enum EngineNodeState { Active, Draining }
public enum EngineNodeHealth { Healthy, Stale, Missing }

public sealed class EngineNode
{
    public string NodeId { get; set; } = "";
    public EngineNodeRole Role { get; set; }
    public Guid Incarnation { get; set; }
    public long AuthorityRevision { get; set; } = 1;
    public EngineNodeState State { get; set; }
    public EngineNodeHealth Health { get; set; }
    // Control's verdict that the node may receive search reads; Gateways route only to routable nodes.
    public bool Routable { get; set; }
    public string EngineRelease { get; set; } = "";
    public int ProtocolVersion { get; set; }
    public int ArtifactFormat { get; set; }
    public long[] SupportedProtocolVersions { get; set; } = [1];
    public long[] SupportedArtifactFormats { get; set; } = [1];
    // The output revision an indexer produces, from registration; 0 for search nodes and indexers that report none.
    public int OutputRevision { get; set; }
    // Every capacity column comes from registration and has one meaning; a column of the other role is 0.
    public int Slots { get; set; }
    // The memory one build may use on an indexer.
    public decimal MaximumBuildMemoryBytes { get; set; }
    // The memory a search node's loads may use: placement admits declared resident bytes and load envelopes against it.
    public decimal ManagedMemoryBytes { get; set; }
    // The disk a search node's cached artifacts may use: placement admits artifact sizes against it.
    public decimal MaximumDiskBytes { get; set; }
    // The largest artifact a search node loads.
    public decimal MaximumArtifactBytes { get; set; }
    // The shard placements a search node accepts.
    public int MaximumAssignments { get; set; }
    public int LoadConcurrency { get; set; }
    // The storage backends a search node reads artifacts from, or an indexer writes them to.
    public string[] StorageBackends { get; set; } = [];
    // The indexer's repository cache from registration; null without a cache.
    public Guid? CacheId { get; set; }
    public string AdvertisedEndpoint { get; set; } = "";
    // The failure domain the node reports at registration; placement spreads replicas across zones.
    public string? Zone { get; set; }
    // Database time of the node's last revocation (`engine-node revoke`): certificates issued before it and incarnations registered before it
    // are refused. Null when the node was never revoked.
    public DateTimeOffset? RevokedBefore { get; set; }
    // Database time at which the process of a search node's current incarnation announced its stop: its calls are fenced and the node is not
    // routable and receives no new copies. Null while no stop is announced and for indexers; the next registration clears it.
    public DateTimeOffset? StoppedAt { get; set; }
    public decimal HeartbeatSequence { get; set; }
    public DateTimeOffset RegisteredAt { get; set; }
    public DateTimeOffset LastHeartbeatAt { get; set; }
}

/// <summary>Retains used process identities so a retired incarnation cannot register again.</summary>
public sealed class EngineIncarnation
{
    public string NodeId { get; set; } = "";
    public Guid Incarnation { get; set; }
    public byte[] RegistrationHash { get; set; } = [];
    public DateTimeOffset RegisteredAt { get; set; }
}
