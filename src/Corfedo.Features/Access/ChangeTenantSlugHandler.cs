using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Hosting;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Features.Access;

/// <summary>
/// Changes the tenant's canonical slug in one transaction. The new slug is recorded as an alias of this tenant unless it already is one; a
/// slug another tenant has used fails as already existing. The change row moves the workspace's canonical host; the previous host stays an
/// alias.
/// </summary>
public sealed class ChangeTenantSlugHandler(CorfedoDbContext db, ICurrentActor invocation, HostingOptions hosting, AuditLog audit, AuditSource source,
    TimeProvider time)
    : IOperationHandler<ChangeTenantSlugRequest, ChangeTenantSlugResponse>
{
    public async ValueTask<ChangeTenantSlugResponse> Handle(ChangeTenantSlugRequest request, CancellationToken cancellationToken)
    {
        if (hosting.IsReserved(request.Slug)) throw new OperationFailure(FailureCode.InvalidArgument, "The slug is reserved.");
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var tenant = await db.Tenants.FromSqlInterpolated($"SELECT * FROM identity.tenants WHERE \"TenantId\" = {invocation.TenantId} FOR UPDATE")
            .SingleAsync(cancellationToken);
        if (tenant.Slug == request.Slug)
        {
            await transaction.CommitAsync(cancellationToken);
            return new() { Slug = tenant.Slug };
        }
        var previous = tenant.Slug;
        tenant.Slug = request.Slug;
        await TenantSlugAliases.RecordAsync(db, invocation.TenantId, request.Slug, time.GetUtcNow(), cancellationToken);
        audit.Append(db, source, AuditActions.TenantSlugChanged.For(AuditRef.Tenant(invocation.TenantId, request.Slug),
            new() { From = previous, To = request.Slug }));
        ChangeFeed.Record(db, ChangeKind.TenantHost, invocation.TenantId, null, 1);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw new OperationFailure(FailureCode.AlreadyExists, "The slug is already in use.");
        }
        await transaction.CommitAsync(cancellationToken);
        return new() { Slug = tenant.Slug };
    }
}
