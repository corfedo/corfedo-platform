using System.Security.Cryptography;
using System.Text.Json;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Search.History;

[Operation("search.read_events.record", PlatformRole.Gateway)]
public sealed record RecordGatewayReadCompleted : IInstallationOperation<Unit>
{
    public required IReadOnlyList<GatewayReadCompleted> Events { get; init; }
}

public sealed class RecordGatewayReadCompletedHandler(CorfedoDbContext db) : IOperationHandler<RecordGatewayReadCompleted, Unit>
{
    public async ValueTask<Unit> Handle(RecordGatewayReadCompleted request, CancellationToken ct)
    {
        if (request.Events.Count > GatewayReadCompletedRecorder.BatchSize) throw new InvalidOperationException("Read event batches are limited to 32 events.");
        var entries = new Dictionary<(Guid Tenant, Guid Actor, string Hash), SearchHistoryEntry>();
        foreach (var activity in request.Events.Where(x => x.RecordsHistory))
        {
            var tenant = activity.TenantId;
            var actor = activity.ActorId;
            var input = activity.Search!;
            var scope = SearchHistoryHandlers.CanonicalScope(input);
            var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { input.Query, input.CaseMode, input.ResultType, Scope = scope }));
            entries[(tenant, actor, Convert.ToHexString(hash))] = new()
            {
                EntryId = Guid.NewGuid(), TenantId = tenant, ActorId = actor, Query = input.Query,
                CaseMode = (SearchHistoryCaseMode)input.CaseMode, ResultType = (SearchHistoryResultType)input.ResultType,
                Scope = SearchHistoryHandlers.ToStored(scope), CanonicalHash = hash
            };
        }

        if (entries.Count == 0) return default;
        var tenants = entries.Keys.Select(x => x.Tenant).Distinct().Order().ToArray();
        var actors = entries.Keys.Select(x => x.Actor).Distinct().Order().ToArray();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // One batch locks all tenant fences first, then all actors, in database identity order. No external work retains these locks.
        var fences = await db.AcrossTenants(db.TenantAccessStates.FromSqlInterpolated($"""
                SELECT * FROM identity.tenant_access WHERE "TenantId" = ANY({tenants}) ORDER BY "TenantId" FOR SHARE
                """))
            .AsNoTracking().ToArrayAsync(ct);
        var lockedActors = await db.Actors.FromSqlInterpolated($"SELECT * FROM identity.actors WHERE \"ActorId\" = ANY({actors}) ORDER BY \"ActorId\" FOR UPDATE")
            .AsNoTracking().ToArrayAsync(ct);
        // Read after the actor locks, so a preference change committed before them is seen. An actor without a preference keeps history.
        var optedOut = await db.SearchHistoryPreferences.IgnoreQueryFilters([CorfedoQueryFilters.ActorPrivacy]).AsNoTracking()
            .Where(x => actors.Contains(x.ActorId) && !x.KeepSearchHistory).Select(x => x.ActorId).ToArrayAsync(ct);
        var enabled = lockedActors.Where(x => x.State == ActorState.Active).Select(x => x.ActorId).Except(optedOut).ToHashSet();
        var memberships = await (from member in db.AcrossTenants(db.Memberships)
            join tenant in db.AcrossTenants(db.Tenants) on member.TenantId equals tenant.TenantId
            where tenants.Contains(member.TenantId) && actors.Contains(member.ActorId) && member.State == MembershipState.Active && tenant.State == TenantState.Active
            select new { member.TenantId, member.ActorId }).ToArrayAsync(ct);
        var fencedTenants = fences.Select(x => x.TenantId).ToHashSet();
        var eligible = memberships.Where(x => fencedTenants.Contains(x.TenantId) && enabled.Contains(x.ActorId)).Select(x => (x.TenantId, x.ActorId)).ToHashSet();
        var now = await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
        // The system operation bypasses privacy only for explicit tenant/actor pairs from eligible internal events.
        var history = db.AcrossTenants(db.SearchHistoryEntries).IgnoreQueryFilters([CorfedoQueryFilters.ActorPrivacy]);
        foreach (var entry in entries.Values.Where(x => eligible.Contains((x.TenantId, x.ActorId))))
        {
            var existing = await history.SingleOrDefaultAsync(x => x.TenantId == entry.TenantId && x.ActorId == entry.ActorId && x.CanonicalHash == entry.CanonicalHash, ct);
            if (existing is null)
            {
                entry.LastSubmittedAt = now;
                db.SearchHistoryEntries.Add(entry);
            }
            else existing.LastSubmittedAt = now;
        }

        await db.SaveChangesAsync(ct);
        foreach (var (tenant, actor) in entries.Values.Select(x => (x.TenantId, x.ActorId)).Distinct().Where(eligible.Contains))
            await history.Where(x => x.TenantId == tenant && x.ActorId == actor).OrderByDescending(x => x.LastSubmittedAt).ThenByDescending(x => x.EntryId)
                .Skip(100).ExecuteDeleteAsync(ct);
        await transaction.CommitAsync(ct);
        return default;
    }
}
