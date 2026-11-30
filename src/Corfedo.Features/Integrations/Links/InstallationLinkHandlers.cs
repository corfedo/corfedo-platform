using System.Globalization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Context;
using Corfedo.Runtime.Paging;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Scheduling.Events;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Integrations.Links;

/// <summary>
/// An installation's external account links, as its administrators list and remove them. Removing one tells its person in the provider
/// (<see cref="IntegrationAccountUnlinked"/>).
/// </summary>
public sealed class InstallationLinkHandlers(CorfedoDbContext db, AuditLog audit, AuditSource source, PlatformEvents events)
    : IOperationHandler<ListInstallationAccountLinksRequest, ListInstallationAccountLinksResponse>,
        IOperationHandler<RemoveInstallationAccountLinkRequest, RemoveInstallationAccountLinkResponse>
{
    private const string Listing = "installation-links";

    public async ValueTask<ListInstallationAccountLinksResponse> Handle(ListInstallationAccountLinksRequest request, CancellationToken cancellationToken)
    {
        if (!await db.IntegrationInstallations.AnyAsync(x => x.InstallationId == request.InstallationId, cancellationToken))
            throw new OperationFailure(FailureCode.NotFound, "The integration does not exist.");
        var links = db.IntegrationAccountLinks.AsNoTracking().Where(x => x.InstallationId == request.InstallationId);
        if (request.Cursor is { } cursor)
        {
            var fields = PageCursor.Decode(cursor, Listing, 4);
            if (fields[1] != request.InstallationId.ToString("N") || !Guid.TryParseExact(fields[3], "N", out var afterId))
                throw new OperationFailure(FailureCode.InvalidArgument, "The cursor does not belong to this listing.");
            var after = new DateTimeOffset(PageCursor.Id(fields[2]), TimeSpan.Zero);
            links = links.Where(x => x.CreatedAt < after || x.CreatedAt == after && x.LinkId.CompareTo(afterId) < 0);
        }
        var page = await (from link in links
                          orderby link.CreatedAt descending, link.LinkId descending
                          select new
                          {
                              link.LinkId, link.ExternalDisplayName, link.ActorId, link.CreatedAt,
                              Name = db.Memberships.Where(m => m.ActorId == link.ActorId).Select(m => m.DisplayName).FirstOrDefault()
                          }).Take(request.Limit + 1).ToListAsync(cancellationToken);
        var more = page.Count > request.Limit;
        if (more) page.RemoveAt(page.Count - 1);
        return new()
        {
            Links = page.Select(x => new InstallationAccountLink
            {
                LinkId = x.LinkId, ExternalDisplayName = x.ExternalDisplayName, ActorId = x.ActorId, ActorName = x.Name, LinkedAt = x.CreatedAt
            }).ToArray(),
            NextCursor = more ? PageCursor.Encode(Listing, request.InstallationId.ToString("N"),
                page[^1].CreatedAt.UtcTicks.ToString(CultureInfo.InvariantCulture), page[^1].LinkId.ToString("N")) : null
        };
    }

    public async ValueTask<RemoveInstallationAccountLinkResponse> Handle(RemoveInstallationAccountLinkRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var found = await (from link in db.IntegrationAccountLinks.AsNoTracking()
                           join installation in db.IntegrationInstallations on link.InstallationId equals installation.InstallationId
                           where link.LinkId == request.LinkId && link.InstallationId == request.InstallationId
                           select new { link, installation.ExternalWorkspaceName }).SingleOrDefaultAsync(cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The linked account does not exist.");
        // Links are append-only; removal deletes the row.
        if (await db.IntegrationAccountLinks.Where(x => x.LinkId == found.link.LinkId).ExecuteDeleteAsync(cancellationToken) == 0)
            throw new OperationFailure(FailureCode.NotFound, "The linked account does not exist.");
        audit.Append(db, source, AccountLinks.Unlinked(found.link, found.ExternalWorkspaceName, AccountUnlinkCause.Administrator));
        await events.PublishAsync(db, AccountLinks.UnlinkedEvent(found.link, IntegrationUnlinkCause.Administrator), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { LinkId = found.link.LinkId };
    }
}
