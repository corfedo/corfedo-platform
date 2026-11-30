using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Paging;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Spending;

public sealed class GetAiSettingsHandler(CorfedoDbContext db) : IOperationHandler<GetAiSettingsRequest, GetAiSettingsResponse>
{
    public async ValueTask<GetAiSettingsResponse> Handle(GetAiSettingsRequest request, CancellationToken cancellationToken)
    {
        var settings = await db.AiTenantSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        return new()
        {
            TenantMonthlyLimit = settings?.TenantMonthlyLimit, ActorMonthlyLimit = settings?.ActorMonthlyLimit,
            Instructions = settings?.Instructions, Revision = settings?.Revision ?? 0, DefaultProfileId = settings?.DefaultProfileId
        };
    }
}

public sealed class SetAiSpendingLimitsHandler(CorfedoDbContext db, ICurrentActor invocation, AuditLog audit, AuditSource source)
    : IOperationHandler<SetAiSpendingLimitsRequest, SetAiSpendingLimitsResponse>
{
    public async ValueTask<SetAiSpendingLimitsResponse> Handle(SetAiSpendingLimitsRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await AiConfigurationLock.AcquireAsync(db, invocation.TenantId, cancellationToken);
        var settings = await TenantAiSettings.LockAsync(db, invocation.TenantId, request.ExpectedRevision, cancellationToken);
        var detail = new AiLimitsChangedDetail
        {
            TenantMonthlyLimit = TenantAiSettings.Change(settings.TenantMonthlyLimit, request.TenantMonthlyLimit),
            ActorMonthlyLimit = TenantAiSettings.Change(settings.ActorMonthlyLimit, request.ActorMonthlyLimit)
        };
        settings.TenantMonthlyLimit = request.TenantMonthlyLimit; settings.ActorMonthlyLimit = request.ActorMonthlyLimit;
        settings.Revision++;
        audit.Append(db, source, AuditActions.AiLimitsChanged.For(AuditRef.Tenant(invocation.TenantId), detail));
        await db.SaveChangesAsync(cancellationToken);
        await ModelPricing.RequireAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Revision = settings.Revision };
    }
}

public sealed class SetAiInstructionsHandler(CorfedoDbContext db, ICurrentActor invocation, AuditLog audit, AuditSource source)
    : IOperationHandler<SetAiInstructionsRequest, SetAiInstructionsResponse>
{
    public async ValueTask<SetAiInstructionsResponse> Handle(SetAiInstructionsRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var settings = await TenantAiSettings.LockAsync(db, invocation.TenantId, request.ExpectedRevision, cancellationToken);
        var change = string.IsNullOrEmpty(settings.Instructions)
            ? string.IsNullOrEmpty(request.Instructions) ? InstructionsChange.Unchanged : InstructionsChange.Set
            : string.IsNullOrEmpty(request.Instructions) ? InstructionsChange.Cleared
            : settings.Instructions == request.Instructions ? InstructionsChange.Unchanged : InstructionsChange.Changed;
        settings.Instructions = request.Instructions;
        settings.Revision++;
        audit.Append(db, source, AuditActions.AiInstructionsChanged.For(AuditRef.Tenant(invocation.TenantId), new() { Change = change }));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Revision = settings.Revision };
    }
}

public sealed class ListAiActorLimitsHandler(CorfedoDbContext db) : IOperationHandler<ListAiActorLimitsRequest, ListAiActorLimitsResponse>
{
    public async ValueTask<ListAiActorLimitsResponse> Handle(ListAiActorLimitsRequest request, CancellationToken cancellationToken)
    {
        var after = KeysetPosition<Guid>.ReadUnkeyed(request.Cursor, "ai-limit-overrides", "");
        var page = await db.AiActorSpendingLimits.AsNoTracking().Where(x => after == null || x.ActorId.CompareTo(after.Id) > 0)
            .OrderBy(x => x.ActorId).Take(request.Limit + 1).ToArrayAsync(cancellationToken);
        Guid[] actors = [.. page.Select(x => x.ActorId)];
        var names = await db.Memberships.IgnoreQueryFilters([CorfedoQueryFilters.SoftDeletion]).AsNoTracking().Where(x => actors.Contains(x.ActorId))
            .ToDictionaryAsync(x => x.ActorId, x => x.DisplayName, cancellationToken);
        var services = (await db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking()
            .Where(x => actors.Contains(x.ActorId) && x.Kind == ActorKind.ServiceAccount).Select(x => x.ActorId).ToArrayAsync(cancellationToken)).ToHashSet();
        return new()
        {
            Overrides = page.Take(request.Limit).Select(x => new AiActorLimit
            {
                ActorId = x.ActorId, MonthlyLimit = x.MonthlyLimit, DisplayName = names.GetValueOrDefault(x.ActorId), ServiceAccount = services.Contains(x.ActorId)
            }).ToArray(),
            NextCursor = page.Length > request.Limit ? KeysetPosition<Guid>.WriteUnkeyed(page[request.Limit - 1].ActorId, "ai-limit-overrides", "") : null
        };
    }
}

public sealed class GetAiActorLimitHandler(CorfedoDbContext db) : IOperationHandler<GetAiActorLimitRequest, GetAiActorLimitResponse>
{
    public async ValueTask<GetAiActorLimitResponse> Handle(GetAiActorLimitRequest request, CancellationToken cancellationToken) => new()
    {
        ActorId = request.ActorId,
        MonthlyLimit = await db.AiActorSpendingLimits.AsNoTracking().Where(x => x.ActorId == request.ActorId)
            .Select(x => (decimal?)x.MonthlyLimit).SingleOrDefaultAsync(cancellationToken)
    };
}

public sealed class SetAiActorLimitHandler(CorfedoDbContext db, ICurrentActor invocation, AuditLog audit, AuditSource source)
    : IOperationHandler<SetAiActorLimitRequest, SetAiActorLimitResponse>
{
    public async ValueTask<SetAiActorLimitResponse> Handle(SetAiActorLimitRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await AiConfigurationLock.AcquireAsync(db, invocation.TenantId, cancellationToken);
        if (!await db.Memberships.AnyAsync(x => x.ActorId == request.ActorId && x.State == MembershipState.Active, cancellationToken))
            throw new OperationFailure(FailureCode.NotFound, "The actor is not an active member.");
        var current = await db.AiActorSpendingLimits.FromSqlInterpolated(
            $"SELECT * FROM ai.actor_spending_limits WHERE \"TenantId\" = {invocation.TenantId} AND \"ActorId\" = {request.ActorId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        var previous = current?.MonthlyLimit;
        if (request.MonthlyLimit is { } limit)
        {
            if (current is null) db.AiActorSpendingLimits.Add(new() { TenantId = invocation.TenantId, ActorId = request.ActorId, MonthlyLimit = limit });
            else current.MonthlyLimit = limit;
        }
        else if (current is not null) db.AiActorSpendingLimits.Remove(current);
        if (previous != request.MonthlyLimit)
            audit.Append(db, source, AuditActions.AiLimitsChanged.For(AuditRef.Tenant(invocation.TenantId), new()
            {
                ActorOverride = TenantAiSettings.Change(previous, request.MonthlyLimit)
            }).With(AuditReferenceRole.Member, AuditRef.Actor(request.ActorId)));
        await db.SaveChangesAsync(cancellationToken);
        await ModelPricing.RequireAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { ActorId = request.ActorId, MonthlyLimit = request.MonthlyLimit };
    }
}

public sealed class GetAiActorUsageHandler(CorfedoDbContext db, ICurrentActor invocation, TimeProvider time)
    : IOperationHandler<GetAiActorUsageRequest, GetAiActorUsageResponse>
{
    public async ValueTask<GetAiActorUsageResponse> Handle(GetAiActorUsageRequest request, CancellationToken cancellationToken)
    {
        var month = SpendingLimits.Month(time.GetUtcNow());
        var tenantLimit = await SpendingLimits.TenantLimitAsync(db, cancellationToken);
        return new()
        {
            Actor = new()
            {
                MonthStart = SpendingLimits.Start(month), ResetsAt = SpendingLimits.ResetsAt(month),
                Amount = await SpendingLimits.ActorSpendAsync(db, invocation.ActorId, month, cancellationToken),
                Limit = await SpendingLimits.ActorLimitAsync(db, invocation.ActorId, cancellationToken)
            },
            TenantLimitReached = tenantLimit is { } limit && await SpendingLimits.TenantSpendAsync(db, month, cancellationToken) >= limit
        };
    }
}

public sealed class GetAiTenantUsageHandler(CorfedoDbContext db, TimeProvider time) : IOperationHandler<GetAiTenantUsageRequest, GetAiTenantUsageResponse>
{
    public async ValueTask<GetAiTenantUsageResponse> Handle(GetAiTenantUsageRequest request, CancellationToken cancellationToken)
    {
        var month = SpendingLimits.Month(time.GetUtcNow());
        return new()
        {
            Tenant = new()
            {
                MonthStart = SpendingLimits.Start(month), ResetsAt = SpendingLimits.ResetsAt(month),
                Amount = await SpendingLimits.TenantSpendAsync(db, month, cancellationToken), Limit = await SpendingLimits.TenantLimitAsync(db, cancellationToken)
            }
        };
    }
}

internal static class TenantAiSettings
{
    /// <summary>Locks the tenant's AI settings row, creating it at revision 0 when the tenant has none, and checks the expected revision.</summary>
    public static async Task<AiTenantSettings> LockAsync(CorfedoDbContext db, Guid tenant, long expectedRevision, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO ai.tenant_settings (\"TenantId\", \"Revision\") VALUES ({tenant}, 0) ON CONFLICT (\"TenantId\") DO NOTHING", cancellationToken);
        var settings = await db.AiTenantSettings.FromSqlInterpolated($"SELECT * FROM ai.tenant_settings WHERE \"TenantId\" = {tenant} FOR UPDATE")
            .SingleAsync(cancellationToken);
        return settings.Revision == expectedRevision ? settings
            : throw new OperationFailure(FailureCode.RevisionChanged, "The AI settings changed. Reload before changing them.");
    }

    /// <summary>The audited change of a limit; null when it is unchanged.</summary>
    public static AuditChange<decimal?>? Change(decimal? from, decimal? to) => from == to ? null : new() { From = from, To = to };
}
