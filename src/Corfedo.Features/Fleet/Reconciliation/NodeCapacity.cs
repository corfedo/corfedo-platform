using Corfedo.Data.Context;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Engine.Protocol.V1;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Fleet.Reconciliation;

/// <summary>
/// What placements hold on a search node: shard assignments, disk for their artifacts, the memory their loads retain, and per tenant
/// placed there the largest partition 0 its module index rebuilds from.
/// </summary>
internal sealed record NodeReservation
{
    public string NodeId { get; init; } = "";
    public int Shards { get; init; }
    public decimal DiskBytes { get; init; }
    /// <summary>The declared <see cref="IndexArtifact.ResidentBytes"/> of the shards.</summary>
    public decimal ResidentBytes { get; init; }
    public IReadOnlyDictionary<Guid, LargestPartition> Tenants { get; init; } = new Dictionary<Guid, LargestPartition>();

    /// <summary>The shards' resident bytes and the base slack of each tenant's module index in service.</summary>
    public decimal MemoryBytes => ResidentBytes + Tenants.Count * (decimal)EngineLimits.ModuleIndexBaseBytes;

    /// <summary>
    /// The largest transient charge of one load: a shard load, or a tenant's module index rebuild. Envelopes do not add up: a load or rebuild
    /// waits while others hold transient memory, so a node needs room for its largest one.
    /// </summary>
    public decimal EnvelopeBytes => Math.Max(Shards > 0 ? EngineLimits.ShardLoadBytes : 0,
        Tenants.Values.Select(NodeCapacity.RebuildBytes).DefaultIfEmpty(0).Max());

    public static NodeReservation operator +(NodeReservation a, NodeReservation b)
    {
        var tenants = new Dictionary<Guid, LargestPartition>(a.Tenants);
        foreach (var (tenant, largest) in b.Tenants)
            tenants[tenant] = tenants.TryGetValue(tenant, out var other) ? largest.Max(other) : largest;
        return a with { Shards = a.Shards + b.Shards, DiskBytes = a.DiskBytes + b.DiskBytes, ResidentBytes = a.ResidentBytes + b.ResidentBytes, Tenants = tenants };
    }
}

/// <summary>The largest size and the largest resident bytes among a tenant's partition 0 shards on a node, each its own maximum; 0 without one.</summary>
internal readonly record struct LargestPartition
{
    public decimal SizeBytes { get; init; }
    public decimal ResidentBytes { get; init; }

    public LargestPartition Max(LargestPartition other) =>
        new() { SizeBytes = Math.Max(SizeBytes, other.SizeBytes), ResidentBytes = Math.Max(ResidentBytes, other.ResidentBytes) };
}

/// <summary>
/// Admits placements against a search node's registered capacity with the engine's load charges (<see cref="EngineLimits"/>):
/// <list type="bullet">
/// <item>memory: the retained bytes plus the largest envelope stay within <see cref="EngineNode.ManagedMemoryBytes"/>. A shard retains its
/// declared <see cref="IndexArtifact.ResidentBytes"/> and loads within <see cref="EngineLimits.ShardLoadBytes"/> more. Each tenant with shards
/// on the node has a module index whose service retains <see cref="EngineLimits.ModuleIndexBaseBytes"/>; the module shares it holds are part
/// of its partition 0 shards' resident bytes. Its rebuild needs <see cref="RebuildBytes"/>;</item>
/// <item>disk: artifact sizes stay within <see cref="EngineNode.MaximumDiskBytes"/>.</item>
/// </list>
/// The engine charges each load and rebuild the same way, so a placement that fits here loads once the node's other loads finish.
/// </summary>
internal static class NodeCapacity
{
    // A partition 0 declares twice its build's module share resident, and a rebuild decodes at most ModuleIndexDecodedPerShareByte bytes
    // per share byte, so its decoded records are at most this factor times the shard's resident bytes.
    private const decimal DecodedPerResidentByte = EngineLimits.ModuleIndexDecodedPerShareByte / 2m;

    /// <summary>
    /// The envelope of a tenant's module index rebuild: <see cref="EngineLimits.ModuleIndexBuildBytes"/>, the replacement's
    /// <see cref="EngineLimits.ModuleIndexBaseBytes"/>, the largest partition 0 size, which bounds its records payload, and one and a half
    /// times the largest partition 0 resident bytes, which bounds what the records decode to.
    /// </summary>
    public static decimal RebuildBytes(LargestPartition largest) => (decimal)EngineLimits.ModuleIndexBuildBytes + EngineLimits.ModuleIndexBaseBytes
        + largest.SizeBytes + Math.Ceiling(DecodedPerResidentByte * largest.ResidentBytes);

    public static NodeReservation Shards(IReadOnlyCollection<IndexArtifact> shards) => new()
    {
        Shards = shards.Count, DiskBytes = shards.Sum(a => (decimal)a.SizeBytes), ResidentBytes = shards.Sum(a => (decimal)a.ResidentBytes),
        Tenants = shards.GroupBy(a => a.TenantId).ToDictionary(g => g.Key, g => g.Where(a => a.Ordinal == 0)
            .Select(a => new LargestPartition { SizeBytes = a.SizeBytes, ResidentBytes = a.ResidentBytes }).Aggregate(default(LargestPartition), (x, y) => x.Max(y)))
    };

    public static bool Fits(EngineNode node, NodeReservation reserved) =>
        reserved.DiskBytes <= node.MaximumDiskBytes && reserved.MemoryBytes + reserved.EnvelopeBytes <= node.ManagedMemoryBytes;

    /// <summary>The node's fullest dimension, which ranks nodes for a placement.</summary>
    public static decimal Load(EngineNode node, NodeReservation reserved) => Math.Max(Math.Max(reserved.DiskBytes / node.MaximumDiskBytes,
        (reserved.MemoryBytes + reserved.EnvelopeBytes) / node.ManagedMemoryBytes), reserved.Shards / (decimal)node.MaximumAssignments);

    /// <summary>
    /// What every tenant's placements hold on the nodes, except the shards of <paramref name="exceptRepository"/>, which the caller's plan
    /// reserves itself.
    /// </summary>
    public static async Task<NodeReservation[]> ReservedAsync(CorfedoDbContext db, string[] nodes, long? exceptRepository, CancellationToken ct)
    {
        var rows = await (from p in db.AcrossTenants(db.DesiredPlacements).AsNoTracking()
                          join a in db.AcrossTenants(db.IndexArtifacts)
                            on new { p.BuildId, p.Kind, p.Ordinal } equals new { a.BuildId, a.Kind, a.Ordinal }
                          where nodes.Contains(p.NodeId) && p.Kind == IndexArtifactKind.Shard && (exceptRepository == null || p.RepositoryId != exceptRepository)
                          group a by new { p.NodeId, p.TenantId } into tenant
                          select new
                          {
                              tenant.Key.NodeId, tenant.Key.TenantId, Shards = tenant.Count(), Disk = tenant.Sum(a => (decimal)a.SizeBytes),
                              Resident = tenant.Sum(a => (decimal)a.ResidentBytes),
                              Size = tenant.Where(a => a.Ordinal == 0).Max(a => (long?)a.SizeBytes) ?? 0,
                              PartitionResident = tenant.Where(a => a.Ordinal == 0).Max(a => (long?)a.ResidentBytes) ?? 0
                          }).ToArrayAsync(ct);
        return rows.GroupBy(x => x.NodeId).Select(node => new NodeReservation
        {
            NodeId = node.Key, Shards = node.Sum(x => x.Shards), DiskBytes = node.Sum(x => x.Disk), ResidentBytes = node.Sum(x => x.Resident),
            Tenants = node.ToDictionary(x => x.TenantId, x => new LargestPartition { SizeBytes = x.Size, ResidentBytes = x.PartitionResident })
        }).ToArray();
    }
}
