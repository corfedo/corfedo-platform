using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Contracts.Integrations;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Scheduling.Events;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Integrations.Links;

/// <summary>
/// Removes a removed member's external account links and unfinished link attempts in the tenant, auditing each link. Invoked for the tenant of
/// the membership removal; a repeat finds nothing to remove. Only links made before the removal go: those recorded below
/// <see cref="CredentialRevision"/>, the member's credential revision the removal advanced to, or every link when it is null. So a removal
/// handled after the member rejoined and linked again leaves the new link. Link attempts are bound to a session and expire with their request,
/// so all of them go. Each removed link tells its person in the provider (<see cref="IntegrationAccountUnlinked"/>).
/// </summary>
[Operation("integrations.links.remove_member", PlatformRole.Gateway)]
public sealed record RemoveMemberLinks : ITenantSystemOperation<int>
{
    public required Guid TenantId { get; init; }
    public required Guid ActorId { get; init; }
    public long? CredentialRevision { get; init; }
}

public sealed class RemoveMemberLinksHandler(CorfedoDbContext db, AuditLog audit, PlatformEvents events) : IOperationHandler<RemoveMemberLinks, int>
{
    public const string Source = "integrations.member-link-removal";

    public async ValueTask<int> Handle(RemoveMemberLinks request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var below = request.CredentialRevision ?? long.MaxValue;
        // The links are locked until they are deleted, so a removal by their person or an administrator meanwhile removes and notices none of them.
        var links = await db.IntegrationAccountLinks.FromSqlInterpolated($"""
            SELECT * FROM channels.integration_account_links WHERE "TenantId" = {request.TenantId} AND "ActorId" = {request.ActorId}
                AND "CredentialRevision" < {below} FOR UPDATE
            """).AsNoTracking().ToListAsync(cancellationToken);
        var ids = links.Select(x => x.LinkId).ToArray();
        var installations = links.Select(x => x.InstallationId).Distinct().ToArray();
        var names = await db.IntegrationInstallations.AsNoTracking().Where(x => installations.Contains(x.InstallationId))
            .ToDictionaryAsync(x => x.InstallationId, x => x.ExternalWorkspaceName, cancellationToken);
        await db.IntegrationAccountLinks.Where(x => ids.Contains(x.LinkId)).ExecuteDeleteAsync(cancellationToken);
        await db.IntegrationLinkAttempts.Where(x => x.ActorId == request.ActorId).ExecuteDeleteAsync(cancellationToken);
        var source = AuditSource.Worker(await audit.SystemActorAsync(db, cancellationToken), Source, request.TenantId);
        foreach (var link in links)
        {
            audit.Append(db, source, AccountLinks.Unlinked(link, names[link.InstallationId], AccountUnlinkCause.MemberRemoved));
            await events.PublishAsync(db, AccountLinks.UnlinkedEvent(link, IntegrationUnlinkCause.MembershipEnded), cancellationToken);
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return links.Count;
    }
}
