using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Corfedo.Runtime.Scheduling.Events;

namespace Corfedo.Features.Integrations.Links;

/// <summary>
/// Completes a link attempt in three steps. The first transaction consumes the attempt, but only for the session and actor that started it;
/// the provider then exchanges the code outside any transaction; the second transaction creates the link if the provider confirmed the
/// request's external user in the installation's workspace, the request is unused, the caller is still an active member and neither the
/// external user nor the caller is linked in the installation. It holds the installation and the membership rows, so an uninstall or
/// a membership removal committing later removes the new link. The provider records its part of the new link in that transaction, and the new
/// link queues the update of the request's prompt.
/// </summary>
public sealed class CompleteLinkHandler(CorfedoDbContext db, ICurrentActor caller, LinkSession session, IEnumerable<IAccountLinkProvider> providers,
    AuditLog audit, AuditSource source, PlatformEvents events, TimeProvider time)
    : IOperationHandler<CompleteIntegrationLinkAttemptRequest, CompleteIntegrationLinkAttemptResponse>
{
    public async ValueTask<CompleteIntegrationLinkAttemptResponse> Handle(CompleteIntegrationLinkAttemptRequest request, CancellationToken cancellationToken)
    {
        IntegrationLinkAttempt attempt;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            var locked = await db.IntegrationLinkAttempts.FromSqlInterpolated($"""
                SELECT * FROM channels.integration_link_attempts WHERE "TenantId" = {caller.TenantId} AND "AttemptId" = {request.AttemptId} FOR UPDATE
                """).SingleOrDefaultAsync(cancellationToken);
            if (locked is null) return Outcome(IntegrationLinkOutcome.Expired, null);
            if (locked.ActorId != caller.ActorId || locked.SessionId != session.SessionId)
                return Outcome(IntegrationLinkOutcome.OtherSession, await ProviderAsync(locked.RequestId, cancellationToken));
            if (locked.UsedAt is not null || locked.ExpiresAt <= time.GetUtcNow())
                return Outcome(IntegrationLinkOutcome.Expired, await ProviderAsync(locked.RequestId, cancellationToken));
            locked.UsedAt = time.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            attempt = locked;
        }
        db.ChangeTracker.Clear();

        var pending = await db.IntegrationLinkRequests.AsNoTracking().SingleOrDefaultAsync(x => x.RequestId == attempt.RequestId, cancellationToken);
        if (pending is null) return Outcome(IntegrationLinkOutcome.Expired, null);
        var installation = await db.IntegrationInstallations.AsNoTracking().SingleAsync(x => x.InstallationId == pending.InstallationId, cancellationToken);
        var kind = (IntegrationProviderKind)installation.Provider;
        if (AccountLinks.Provider(providers, installation.Provider) is not { } provider) return Outcome(IntegrationLinkOutcome.ProviderUnavailable, kind);
        var identity = await provider.ConfirmAsync(AccountLinks.Installation(installation), request.Code, attempt.CodeVerifier, cancellationToken);
        if (identity is null) return Outcome(IntegrationLinkOutcome.ProviderUnavailable, kind);
        if (!string.Equals(identity.ExternalUserId, pending.ExternalUserId, StringComparison.Ordinal)
            || !string.Equals(identity.ExternalWorkspaceId, installation.ExternalWorkspaceId, StringComparison.Ordinal))
            return Outcome(IntegrationLinkOutcome.IdentityMismatch, kind);

        try
        {
            return await LinkAsync(attempt.RequestId, installation.InstallationId, kind, provider, cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Outcome(IntegrationLinkOutcome.AlreadyLinked, kind);
        }
    }

    // Locks the installation before the request, in the order uninstall takes them, so the two cannot deadlock.
    private async Task<CompleteIntegrationLinkAttemptResponse> LinkAsync(Guid requestId, Guid installationId, IntegrationProviderKind kind,
        IAccountLinkProvider provider, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var installation = await db.IntegrationInstallations.FromSqlInterpolated($"""
            SELECT * FROM channels.integration_installations WHERE "TenantId" = {caller.TenantId} AND "InstallationId" = {installationId} FOR SHARE
            """).AsNoTracking().SingleAsync(cancellationToken);
        if (installation.State == IntegrationInstallationState.Uninstalled) return Outcome(IntegrationLinkOutcome.Expired, kind);
        var pending = await db.IntegrationLinkRequests.FromSqlInterpolated($"""
            SELECT * FROM channels.integration_link_requests WHERE "TenantId" = {caller.TenantId} AND "RequestId" = {requestId} FOR UPDATE
            """).SingleOrDefaultAsync(cancellationToken);
        var now = time.GetUtcNow();
        if (pending is null || pending.UsedAt is not null || pending.ExpiresAt <= now) return Outcome(IntegrationLinkOutcome.Expired, kind);
        var membership = await db.Memberships.FromSqlInterpolated($"""
            SELECT * FROM identity.memberships WHERE "TenantId" = {caller.TenantId} AND "ActorId" = {caller.ActorId} FOR SHARE
            """).AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (membership is not { State: MembershipState.Active, RemovedAt: null }) return Outcome(IntegrationLinkOutcome.NotMember, kind);
        if (await AccountLinks.LinkedAsync(db, installation.InstallationId, pending.ExternalUserId, caller.ActorId, cancellationToken))
            return Outcome(IntegrationLinkOutcome.AlreadyLinked, kind);

        var link = new IntegrationAccountLink
        {
            LinkId = Guid.NewGuid(), TenantId = caller.TenantId, InstallationId = installation.InstallationId, ExternalUserId = pending.ExternalUserId,
            ExternalDisplayName = pending.ExternalDisplayName, ActorId = caller.ActorId, CredentialRevision = membership.CredentialRevision,
            CreatedAt = now
        };
        db.IntegrationAccountLinks.Add(link);
        pending.UsedAt = now;
        await provider.LinkedAsync(db, link, requestId, cancellationToken);
        audit.Append(db, source, AuditActions.IntegrationAccountLinked.For(AuditRef.IntegrationInstallation(installation.InstallationId,
            installation.ExternalWorkspaceName), new() { ExternalUserId = link.ExternalUserId }).With(AuditReferenceRole.Member, AuditRef.Actor(caller.ActorId)));
        await events.PublishAsync(db, new IntegrationLinkPromptUpdate { TenantId = caller.TenantId, RequestId = requestId }, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Outcome = IntegrationLinkOutcome.Linked, Link = AccountLinks.Summary(link, installation), Provider = kind };
    }

    private static CompleteIntegrationLinkAttemptResponse Outcome(IntegrationLinkOutcome outcome, IntegrationProviderKind? provider) =>
        new() { Outcome = outcome, Provider = provider };

    // The provider of the request's installation; null once the request is gone.
    private async Task<IntegrationProviderKind?> ProviderAsync(Guid requestId, CancellationToken cancellationToken) =>
        await db.IntegrationLinkRequests.AsNoTracking().Where(x => x.RequestId == requestId)
            .Join(db.IntegrationInstallations, x => x.InstallationId, x => x.InstallationId, (_, installation) => (IntegrationProviderKind?)installation.Provider)
            .SingleOrDefaultAsync(cancellationToken);
}
