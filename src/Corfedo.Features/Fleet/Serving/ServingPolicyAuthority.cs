using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Fleet;
using Microsoft.EntityFrameworkCore;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Corfedo.Data.Entities.System;

namespace Corfedo.Features.Fleet.Serving;

/// <summary>
/// The serving policy a <c>serving-policy configure</c> file declares. With <see cref="ExpectedRevision"/> the policy replaces only that
/// revision of the current policy; without it the policy replaces the current policy at any revision.
/// </summary>
public sealed record ServingPolicyConfiguration
{
    public long? ExpectedRevision { get; init; }
    public int ReplicaCount { get; init; } = 1;
    public int RetentionSeconds { get; init; } = 300;
}

/// <summary>
/// Changes the installation's serving policy (<c>serving-policy configure</c>). A new revision invalidates the repository reconcile source, so
/// every repository record runs once under it; runs that captured the previous revision commit nothing. A configuration equal to the
/// current policy changes nothing. Returns the current revision.
/// </summary>
[Operation("fleet.serving_policy.configure", PlatformRole.Operator)]
public sealed record ConfigureServingPolicy : IInstallationOperation<long>
{
    public required ServingPolicyConfiguration Configuration { get; init; }

    public void Validate()
    {
        if (Configuration.ExpectedRevision < 1 || Configuration.ReplicaCount is < 1 or > 3
            || Configuration.RetentionSeconds is < 30 or > 3600)
            throw new OperationFailure(FailureCode.InvalidArgument, "Serving policy requires replicas 1–3, retention 30–3600 seconds and, when it names an expected revision, one of at least 1.");
    }
}

public sealed class ConfigureServingPolicyHandler(CorfedoDbContext db, AuditLog audit, FleetDemand demand) : IOperationHandler<ConfigureServingPolicy, long>
{
    public async ValueTask<long> Handle(ConfigureServingPolicy request, CancellationToken ct)
    {
        var configuration = request.Configuration;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '2s'", ct);
        // The invalidation comes before the transaction's row locks; an unchanged policy rolls it back.
        await demand.PolicyChangedAsync(db, ct);
        var current = await db.ServingPolicies.FromSqlRaw("SELECT * FROM serving.policy WHERE \"Id\" = 1 FOR UPDATE").SingleAsync(ct);
        if (current.ReplicaCount == configuration.ReplicaCount && current.RetentionSeconds == configuration.RetentionSeconds) return current.Revision;
        if (configuration.ExpectedRevision is { } expected && current.Revision != expected)
            throw new OperationFailure(FailureCode.RevisionChanged, "Serving policy changed. Read its current revision before editing.");
        current.ReplicaCount = configuration.ReplicaCount; current.RetentionSeconds = configuration.RetentionSeconds;
        current.Revision = checked(current.Revision + 1);
        audit.Append(db, AuditSource.Operator(await audit.SystemActorAsync(db, ct), "serving-policy configure"), AuditActions.ServingPolicyConfigured
            .For(AuditRef.Installation(), new() { Revision = current.Revision }).WithTime(await FleetDatabaseClock.ReadAsync(db, ct)));
        ChangeFeed.Record(db, ChangeKind.ServingPolicy, null, null, current.Revision);
        await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        return current.Revision;
    }
}

internal static class ServingPolicyAuthority
{
    // Short shared policy locking serializes only the final transition against an administrative policy update.
    public static async Task<ServingPolicyState?> LockAsync(CorfedoDbContext db, long revision, CancellationToken ct)
    {
        var state = await db.ServingPolicies.FromSqlRaw("SELECT * FROM serving.policy WHERE \"Id\" = 1 FOR SHARE").AsNoTracking().SingleAsync(ct);
        return state.Revision == revision ? state : null;
    }
}
