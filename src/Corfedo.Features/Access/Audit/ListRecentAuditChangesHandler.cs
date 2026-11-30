using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Audit;

/// <summary>The workspace's latest settings changes for the Settings overview; not audited as a read of the audit log.</summary>
public sealed class ListRecentAuditChangesHandler(CorfedoDbContext db, OperationAccess access, AuditLog audit)
    : IOperationHandler<ListRecentAuditChangesRequest, ListRecentAuditChangesResponse>
{
    private static readonly string[] Changes = AuditEventSummaries.Actions([], AuditEventKind.Change);

    public async ValueTask<ListRecentAuditChangesResponse> Handle(ListRecentAuditChangesRequest request, CancellationToken cancellationToken)
    {
        var tenant = access.Tenant.TenantId;
        var page = await db.AuditEvents.AsNoTracking().Where(x => x.TenantId == tenant && Changes.Contains(x.Action))
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.AuditEventId).Take(request.Limit)
            .TagWith("Recent audit changes").ToListAsync(cancellationToken);
        return new() { Events = await AuditEventSummaries.DescribeAsync(db, audit, tenant, page, cancellationToken) };
    }
}
