using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Runtime.Execution;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Runs;

/// <summary>
/// Gateway's view of a tool call's authority: derived from the stored run, whatever the executor asserted beyond the tenant, run and call.
/// Gateway then evaluates current entitlements against it, so a suspended member or a removed resource still fails the call.
/// </summary>
public sealed class RunBoundAuthority(CorfedoDbContext db, TimeProvider time) : IRunBoundAuthority
{
    public async ValueTask<InvocationAuthority?> ResolveAsync(InvocationAuthority asserted, CancellationToken cancellationToken)
    {
        var (tenant, run, call) = (asserted.TenantId, asserted.Provenance.RunId, asserted.Provenance.ToolInvocationId);
        if (run is null || call is not { } invocation) return null;
        var now = time.GetUtcNow();
        var stored = await StoredRunAuthority.Of(db.AgentRuns.AsNoTracking()
            .Where(x => x.TenantId == tenant && x.Id == run && x.Outcome == null && x.CancellationRequestedAt == null && x.Deadline > now
                && db.ToolInvocations.Any(i => i.TenantId == tenant && i.RunId == x.Id && i.ToolInvocationId == invocation
                    && i.State == ToolInvocationState.Started)))
            .SingleOrDefaultAsync(cancellationToken);
        return stored?.Invocation(invocation, asserted.ValidUntil);
    }
}
