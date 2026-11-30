using Corfedo.Ai.Spending;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Traces;

public sealed class GetAgentTraceLevelsHandler(CorfedoDbContext db, OperationAccess access, AgentTraceAccess traces, AgentTraceOptions ceiling)
    : IOperationHandler<GetAgentTraceLevelsRequest, GetAgentTraceLevelsResponse>
{
    public async ValueTask<GetAgentTraceLevelsResponse> Handle(GetAgentTraceLevelsRequest request, CancellationToken cancellationToken)
    {
        var tenant = access.Tenant;
        var scopes = await traces.ScopesAsync(cancellationToken);
        var stored = await TraceLevels.ReadAsync(db, tenant.TenantId, cancellationToken);
        return new()
        {
            Access = new() { OwnRuns = (AiTraceLevels)scopes.OwnRuns, EveryRun = (AiTraceLevels)scopes.EveryRun },
            Setting = (tenant.Permissions & TenantPermissions.SettingsWrite) != 0 ? TraceLevels.Setting(stored.OwnRuns, stored.EveryRun, ceiling) : null,
            Revision = stored.Revision
        };
    }
}

/// <summary>Changes what members see of their own runs and what holders of AgentTracesRead see of every run, within the installation ceiling.</summary>
public sealed class SetAgentTraceLevelsHandler(CorfedoDbContext db, ICurrentActor invocation, AuditLog audit, AuditSource source, AgentTraceOptions ceiling)
    : IOperationHandler<SetAgentTraceLevelsRequest, SetAgentTraceLevelsResponse>
{
    public async ValueTask<SetAgentTraceLevelsResponse> Handle(SetAgentTraceLevelsRequest request, CancellationToken cancellationToken)
    {
        var (own, every) = ((AgentTraceLevels)request.OwnRuns, (AgentTraceLevels)request.EveryRun);
        if ((every & ~ceiling.AdministratorLevels) != 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "This installation does not allow these levels for every run.");
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var settings = await TenantAiSettings.LockAsync(db, invocation.TenantId, request.ExpectedRevision, cancellationToken);
        if (settings.OwnRunTraces != own || settings.EveryRunTraces != every)
        {
            audit.Append(db, source, AuditActions.AgentTracesChanged.For(AuditRef.Tenant(invocation.TenantId),
                new() { From = TraceLevels.Name(settings.OwnRunTraces, settings.EveryRunTraces), To = TraceLevels.Name(own, every) }));
            (settings.OwnRunTraces, settings.EveryRunTraces) = (own, every);
            settings.Revision++;
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new() { Setting = TraceLevels.Setting(own, every, ceiling), Revision = settings.Revision };
    }
}

/// <summary>The tenant's Own runs and Every run levels, stored on its AI settings row; a tenant without a row has the defaults.</summary>
internal static class TraceLevels
{
    /// <summary>The stored levels with the row's revision; revision 0 and the defaults when the tenant has no row.</summary>
    public static async Task<(AgentTraceLevels OwnRuns, AgentTraceLevels EveryRun, long Revision)> ReadAsync(CorfedoDbContext db, Guid tenant,
        CancellationToken cancellationToken)
    {
        var stored = await db.AiTenantSettings.AsNoTracking().Where(x => x.TenantId == tenant)
            .Select(x => new { x.OwnRunTraces, x.EveryRunTraces, x.Revision }).SingleOrDefaultAsync(cancellationToken);
        if (stored is not null) return (stored.OwnRunTraces, stored.EveryRunTraces, stored.Revision);
        var defaults = new AiTenantSettings();
        return (defaults.OwnRunTraces, defaults.EveryRunTraces, defaults.Revision);
    }

    public static TenantAgentTraces Setting(AgentTraceLevels own, AgentTraceLevels every, AgentTraceOptions ceiling) => new()
    {
        OwnRuns = (AiTraceLevels)own, EveryRun = (AiTraceLevels)every, EveryRunCeiling = (AiTraceLevels)ceiling.AdministratorLevels
    };

    // For example "own_runs: structure, content, costs; every_run: none".
    public static string Name(AgentTraceLevels own, AgentTraceLevels every) => $"own_runs: {Levels(own)}; every_run: {Levels(every)}";

    private static string Levels(AgentTraceLevels levels) => levels == AgentTraceLevels.None ? "none"
        : string.Join(", ", Enum.GetValues<AgentTraceLevels>().Where(x => x != AgentTraceLevels.None && (levels & x) != 0).Select(AuditNames.Of));
}
