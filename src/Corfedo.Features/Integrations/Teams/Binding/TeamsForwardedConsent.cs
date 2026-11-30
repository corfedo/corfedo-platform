using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Runtime.Hosting;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Integrations.Teams.Binding;

/// <summary>
/// The admin consent address a forwarded consent link leads to, for a forwarded binding that waits for consent; null for any other. Served by
/// the webhooks role without a Corfedo session: the pending binding's ID grants nothing by itself. An installation operation invoked unbound.
/// </summary>
[Operation("integrations.teams_bindings.forward", PlatformRole.Webhooks)]
public sealed record ForwardTeamsConsentRequest : IInstallationOperation<string?>
{
    public required Guid PendingBindingId { get; init; }
}

public enum ForwardedConsentOutcome { Recorded = 0, Declined = 1, Expired = 2 }

/// <summary>
/// Records Entra's answer to a forwarded consent link on its pending binding: the consenting tenant of a granted consent, or a declined one. It
/// creates no installation: the administrator who started the binding confirms the tenant. Expired: the binding does not wait for consent.
/// An installation operation invoked unbound by the webhooks role.
/// </summary>
[Operation("integrations.teams_bindings.record_consent", PlatformRole.Webhooks)]
public sealed record RecordTeamsConsentRequest : IInstallationOperation<ForwardedConsentOutcome>
{
    public required Guid PendingBindingId { get; init; }
    public required bool AdminConsent { get; init; }
    public Guid? Tenant { get; init; }
}

/// <summary>
/// The webhooks role's part of a forwarded binding, without a Corfedo session: where its consent link leads, and Entra's answer recorded on it.
/// Only a forwarded binding that waits for consent, has not expired and whose app is ready is served; consent records which Entra tenant
/// approved the app and creates nothing.
/// </summary>
public sealed class TeamsForwardedConsentHandlers(CorfedoDbContext db, HostingOptions hosting, TimeProvider time)
    : IOperationHandler<ForwardTeamsConsentRequest, string?>, IOperationHandler<RecordTeamsConsentRequest, ForwardedConsentOutcome>
{
    public async ValueTask<string?> Handle(ForwardTeamsConsentRequest request, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var row = await (from p in db.AcrossTenants(db.IntegrationPendingInstalls).AsNoTracking()
                         join b in db.AcrossTenants(db.TeamsPendingBindings).AsNoTracking() on p.PendingId equals b.PendingId
                         join a in db.AcrossTenants(db.IntegrationApps).AsNoTracking() on p.AppId equals a.AppId
                         join t in db.AcrossTenants(db.TeamsApps).AsNoTracking() on p.AppId equals t.AppId
                         join s in db.AcrossTenants(db.Tenants).AsNoTracking() on p.TenantId equals s.TenantId
                         where p.PendingId == request.PendingBindingId && b.Forwarded && b.Consent == null && b.End == null && p.UsedAt == null
                             && p.ExpiresAt > now && a.State == IntegrationAppState.Ready
                         select new { t.ApplicationId, t.HomeTenantId, DeploymentApp = t.TenantId == null, s.Slug }).SingleOrDefaultAsync(cancellationToken);
        if (row?.ApplicationId is not { } applicationId) return null;
        var redirect = TeamsAddresses.ForwardedConsentCallback(TeamsAddresses.WebhooksOrigin(hosting, row.Slug, row.DeploymentApp));
        return TeamsAddresses.AdminConsent(TeamsAddresses.ConsentTenant(row.HomeTenantId, row.DeploymentApp), applicationId, redirect,
            request.PendingBindingId.ToString("D")).AbsoluteUri;
    }

    public async ValueTask<ForwardedConsentOutcome> Handle(RecordTeamsConsentRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var binding = await db.AcrossTenants(db.TeamsPendingBindings.FromSqlInterpolated(
            $"SELECT * FROM channels.teams_pending_bindings WHERE \"PendingId\" = {request.PendingBindingId} FOR UPDATE")).SingleOrDefaultAsync(cancellationToken);
        var now = time.GetUtcNow();
        var open = binding is { Forwarded: true, Consent: null, End: null } && await db.AcrossTenants(db.IntegrationPendingInstalls)
            .AnyAsync(x => x.PendingId == request.PendingBindingId && x.UsedAt == null && x.ExpiresAt > now, cancellationToken);
        if (!open) return ForwardedConsentOutcome.Expired;
        var granted = request.AdminConsent && request.Tenant is { } tenant && tenant != Guid.Empty;
        (binding!.Consent, binding.ConsentTenantId, binding.ConsentAt) =
            (granted ? TeamsConsentOutcome.Granted : TeamsConsentOutcome.Declined, granted ? request.Tenant : null, now);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return granted ? ForwardedConsentOutcome.Recorded : ForwardedConsentOutcome.Declined;
    }
}
