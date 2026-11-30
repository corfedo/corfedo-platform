using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Context;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Scheduling.Events;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Integrations.Links;

/// <summary>The caller's own external account links. Removing one tells its person in the provider (<see
/// cref="IntegrationAccountUnlinked"/>).</summary>
public sealed class LinkHandlers(CorfedoDbContext db, ICurrentActor caller, AuditLog audit, AuditSource source, PlatformEvents events)
    : IOperationHandler<ListIntegrationAccountLinksRequest, ListIntegrationAccountLinksResponse>,
        IOperationHandler<RemoveIntegrationAccountLinkRequest, RemoveIntegrationAccountLinkResponse>
{
    public async ValueTask<ListIntegrationAccountLinksResponse> Handle(ListIntegrationAccountLinksRequest request, CancellationToken cancellationToken)
    {
        var links = await (from link in db.IntegrationAccountLinks.AsNoTracking()
                           join installation in db.IntegrationInstallations.AsNoTracking() on link.InstallationId equals installation.InstallationId
                           where link.ActorId == caller.ActorId
                           orderby link.CreatedAt descending, link.LinkId
                           select new { link, installation }).ToListAsync(cancellationToken);
        return new() { Links = links.Select(x => AccountLinks.Summary(x.link, x.installation)).ToArray() };
    }

    public async ValueTask<RemoveIntegrationAccountLinkResponse> Handle(RemoveIntegrationAccountLinkRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var found = await (from link in db.IntegrationAccountLinks.AsNoTracking()
                           join installation in db.IntegrationInstallations on link.InstallationId equals installation.InstallationId
                           where link.LinkId == request.LinkId && link.ActorId == caller.ActorId
                           select new { link, installation.ExternalWorkspaceName }).SingleOrDefaultAsync(cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The linked account does not exist.");
        // Links are append-only; removal deletes the row.
        if (await db.IntegrationAccountLinks.Where(x => x.LinkId == found.link.LinkId).ExecuteDeleteAsync(cancellationToken) == 0)
            throw new OperationFailure(FailureCode.NotFound, "The linked account does not exist.");
        audit.Append(db, source, AccountLinks.Unlinked(found.link, found.ExternalWorkspaceName, AccountUnlinkCause.Requested));
        await events.PublishAsync(db, AccountLinks.UnlinkedEvent(found.link, IntegrationUnlinkCause.Person), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { LinkId = found.link.LinkId };
    }
}
