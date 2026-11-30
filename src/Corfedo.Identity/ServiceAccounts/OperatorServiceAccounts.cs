using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.ServiceAccounts;

/// <summary>Creates a service account in the active workspace <see cref="TenantId"/> (<c>service-account create</c>).</summary>
[Operation("identity.service_accounts.operator_create", PlatformRole.Operator)]
public sealed record OperatorCreateServiceAccount : ITenantSystemOperation<OperatorServiceAccountCreated>
{
    public required Guid TenantId { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public required IReadOnlyList<TenantRole> TenantRoles { get; init; }
    public required IReadOnlyList<long> RepositoryReaderIds { get; init; }
}

public sealed record OperatorServiceAccountCreated
{
    public required Guid ActorId { get; init; }
    public required long Revision { get; init; }
    public required long AccessRevision { get; init; }
}

public sealed class OperatorCreateServiceAccountHandler(CorfedoDbContext db, AuditLog audit, TimeProvider time)
    : IOperationHandler<OperatorCreateServiceAccount, OperatorServiceAccountCreated>
{
    public async ValueTask<OperatorServiceAccountCreated> Handle(OperatorCreateServiceAccount request, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var access = await TenantAccessLock.AcquireAsync(db, request.TenantId, ct);
        if (access is null || !await db.Tenants.AnyAsync(x => x.TenantId == request.TenantId && x.State == TenantState.Active, ct))
            throw new OperationFailure(FailureCode.NotFound, "An active tenant is required.");
        var source = AuditSource.Operator(await audit.SystemActorAsync(db, ct), "service-account create");
        var profile = await ServiceAccountMutation.CreateAsync(db, access, audit, source, request.Name, request.Description, request.TenantRoles,
            request.RepositoryReaderIds, time.GetUtcNow(), ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new() { ActorId = profile.ActorId, Revision = profile.Revision, AccessRevision = access.Revision };
    }
}
