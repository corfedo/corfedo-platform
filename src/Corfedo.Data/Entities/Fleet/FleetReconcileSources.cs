using System.Globalization;
using Corfedo.Work;

namespace Corfedo.Data.Entities.Fleet;

/// <summary>The record of one repository's placement reconciliation.</summary>
public readonly record struct FleetRepositoryKey
{
    public required Guid TenantId { get; init; }
    public required long RepositoryId { get; init; }
}

/// <summary>
/// The Corfedo Work reconcile source of fleet reconciliation: a repository's placements and publication (<see cref="RepositoryReconciliation"/>,
/// keyed by tenant and repository), partitioned by tenant, with follow-up runs for requests that arrive during a run. The columns follow the
/// platform's quoted Pascal case names. <see cref="Repositories"/> is the definition the model maps and that requests and invalidations use;
/// Control reconciles with its own policy (<see cref="DefineRepositories"/>), which changes no column.
/// </summary>
public static class FleetReconcileSources
{
    public const string RepositoryName = "fleet.repository";

    public static readonly LeaseFields LeaseFields = new()
    {
        DueAt = "DueAt", LeaseOwner = "LeaseOwner", LeaseEpoch = "LeaseEpoch", LeaseExpiresAt = "LeaseExpiresAt", Takeovers = "Takeovers",
        Failures = "Failures", SettledEpoch = "SettledEpoch", LeaseOutstanding = "LeaseOutstanding", SettleFailures = "SettleFailures",
        SettleRetryAt = "SettleRetryAt", CancelRequestedAt = "CancelRequestedAt", ExecutionId = "ExecutionId", EndedCompletionId = "EndedCompletionId",
        EndedDigest = "EndedDigest"
    };

    public static readonly ReconcileFields Fields = new()
    {
        RequestedRevision = "RequestedRevision", ClaimedRevision = "ClaimedRevision", ConvergedRevision = "ConvergedRevision",
        FirstRequestedAt = "FirstRequestedAt", NotBefore = "NotBefore", AttemptedGeneration = "AttemptedGeneration",
        ConvergedGeneration = "ConvergedGeneration"
    };

    public static readonly ReconcileSource<FleetRepositoryKey> Repositories = DefineRepositories(new() { Lease = new() { Duration = TimeSpan.FromSeconds(30) } });

    public static ReconcileSource<FleetRepositoryKey> DefineRepositories(ReconcilePolicy policy) =>
        ReconcileSource.Define(RepositoryName, StoreLocation.Table("serving", "repository_reconciliation"), new RepositoryKeyCodec(), policy,
            nameof(RepositoryReconciliation.TenantId), LeaseFields, Fields);

    // The canonical form is "<tenant>/<repository>".
    private sealed class RepositoryKeyCodec : IKeyCodec<FleetRepositoryKey>
    {
        public IReadOnlyList<KeyField> Fields { get; } =
            [new(nameof(RepositoryReconciliation.TenantId), KeyFieldType.Guid), new(nameof(RepositoryReconciliation.RepositoryId), KeyFieldType.Int64)];

        public void Write(FleetRepositoryKey key, IKeyWriter writer)
        {
            writer.Write(key.TenantId);
            writer.Write(key.RepositoryId);
        }

        public FleetRepositoryKey Read(IKeyReader reader) => new() { TenantId = reader.ReadGuid(), RepositoryId = reader.ReadInt64() };

        public string Format(FleetRepositoryKey key) => key.TenantId.ToString("D") + "/" + key.RepositoryId.ToString(CultureInfo.InvariantCulture);

        public FleetRepositoryKey Parse(string value)
        {
            var separator = value.IndexOf('/', StringComparison.Ordinal);
            return new()
            {
                TenantId = Guid.ParseExact(value[..separator], "D"),
                RepositoryId = long.Parse(value[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture)
            };
        }
    }
}
