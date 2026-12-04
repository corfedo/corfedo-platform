using Corfedo.Data.Context;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Engine.Protocol.V1;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Fleet.Reconciliation;

/// <summary>What placements hold on a search node: shard assignments, disk for their artifacts and the memory their loads retain.</summary>
internal sealed record NodeReservation
{
    public string NodeId { get; init; } = "";
    public int Shards { get; init; }
    public decimal DiskBytes { get; init; }
    /// <summary>The declared <see cref="IndexArtifact.ResidentBytes"/> of the shards.</summary>
    public decimal ResidentBytes { get; init; }

    /// <summary>
    /// The transient charge of one shard load. Envelopes do not add up: a load waits while others hold transient memory, so a node needs
    /// room for one.
    /// </summary>
    public decimal EnvelopeBytes => Shards > 0 ? EngineLimits.ShardLoadBytes : 0;

    public static NodeReservation operator +(NodeReservation a, NodeReservation b) =>
        a with { Shards = a.Shards + b.Shards, DiskBytes = a.DiskBytes + b.DiskBytes, ResidentBytes = a.ResidentBytes + b.ResidentBytes };
}

/// <summary>
/// Admits placements against a search node's registered capacity with the engine's load charges (<see cref="EngineLimits"/>):
/// <list type="bullet">
/// <item>memory: the declared <see cref="IndexArtifact.ResidentBytes"/> of the node's shards plus one <see cref="EngineLimits.ShardLoadBytes"/>
/// stay within <see cref="EngineNode.ManagedMemoryBytes"/>. A shard's resident bytes include its superindex share and, for a partition 0,
/// its build's module share; the engine compacts both indexes in memory outside the managed memory it registers;</item>
/// <item>disk: artifact sizes stay within <see cref="EngineNode.MaximumDiskBytes"/>.</item>
/// </list>
/// The engine admits each load the same way, so a placement that fits here loads once the node's other loads finish.
/// </summary>
internal static class NodeCapacity
{
    public static NodeReservation Shards(IReadOnlyCollection<IndexArtifact> shards) => new()
    {
        Shards = shards.Count, DiskBytes = shards.Sum(a => (decimal)a.SizeBytes), ResidentBytes = shards.Sum(a => (decimal)a.ResidentBytes)
    };

    public static bool Fits(EngineNode node, NodeReservation reserved) =>
        reserved.DiskBytes <= node.MaximumDiskBytes && reserved.ResidentBytes + reserved.EnvelopeBytes <= node.ManagedMemoryBytes;

    /// <summary>The node's fullest dimension, which ranks nodes for a placement.</summary>
    public static decimal Load(EngineNode node, NodeReservation reserved) => Math.Max(Math.Max(reserved.DiskBytes / node.MaximumDiskBytes,
        (reserved.ResidentBytes + reserved.EnvelopeBytes) / node.ManagedMemoryBytes), reserved.Shards / (decimal)node.MaximumAssignments);

    /// <summary>
    /// What every tenant's placements hold on the nodes, except the shards of <paramref name="exceptRepository"/>, which the caller's plan
    /// reserves itself.
    /// </summary>
    public static async Task<NodeReservation[]> ReservedAsync(CorfedoDbContext db, string[] nodes, long? exceptRepository, CancellationToken ct) =>
        await (from p in db.AcrossTenants(db.DesiredPlacements).AsNoTracking()
               join a in db.AcrossTenants(db.IndexArtifacts)
                 on new { p.BuildId, p.Kind, p.Ordinal } equals new { a.BuildId, a.Kind, a.Ordinal }
               where nodes.Contains(p.NodeId) && p.Kind == IndexArtifactKind.Shard && (exceptRepository == null || p.RepositoryId != exceptRepository)
               group a by p.NodeId into node
               select new NodeReservation
               {
                   NodeId = node.Key, Shards = node.Count(), DiskBytes = node.Sum(a => (decimal)a.SizeBytes), ResidentBytes = node.Sum(a => (decimal)a.ResidentBytes)
               }).ToArrayAsync(ct);
}
