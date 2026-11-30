using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Corfedo.Identity.ApiKeys;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.Policies;

public sealed class SetTenantApiKeyPolicyHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller,
    ApiKeyLimits installation, AuditLog audit, AuditSource source) : IOperationHandler<SetTenantApiKeyPolicyRequest, SetTenantApiKeyPolicyResponse>
{
    public async ValueTask<SetTenantApiKeyPolicyResponse> Handle(SetTenantApiKeyPolicyRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // The tenant lock also serializes creation when there is no policy row to lock.
        var access = await TenantAccessLock.AcquireAsync(db, caller.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        if (access is null) throw new OperationFailure(FailureCode.NotFound, "The tenant does not exist.");
        var policy = await db.ClientPolicies.SingleOrDefaultAsync(cancellationToken);
        if ((policy?.Revision ?? 0) != request.ExpectedRevision)
            throw new OperationFailure(FailureCode.RevisionChanged, "The API-key policy changed. Reload before editing.");
        if (policy is null) db.ClientPolicies.Add(policy = new() { TenantId = caller.TenantId });
        else policy.Revision = checked(policy.Revision + 1);
        var detail = new ApiKeyPolicyChangedDetail
        {
            PersonalApiKeys = AuditChange.Of(AuditNames.Of(policy.PersonalApiKeys), AuditNames.Of((ApiKeyPolicySetting)request.PersonalApiKeys)),
            PersonalMaxLifetimeDays = AuditChange.Of(policy.PersonalApiKeyMaxLifetimeSeconds / 86400, request.PersonalMaxLifetimeDays),
            ServiceMaxLifetimeDays = AuditChange.Of(policy.ServiceApiKeyMaxLifetimeSeconds / 86400, request.ServiceMaxLifetimeDays)
        };
        policy.PersonalApiKeys = (ApiKeyPolicySetting)request.PersonalApiKeys;
        policy.PersonalApiKeyMaxLifetimeSeconds = request.PersonalMaxLifetimeDays * 86400;
        policy.ServiceApiKeyMaxLifetimeSeconds = request.ServiceMaxLifetimeDays * 86400;
        // Credential admission caches the tenant policy; the access row announces the change. The policy has its own
        // revision, so the tenant access revision that members are edited against stays unchanged.
        ChangeFeed.Record(db, ChangeKind.TenantAccess, caller.TenantId, null, access.Revision);
        audit.Append(db, source, AuditActions.ApiKeyPolicyChanged.For(AuditRef.Tenant(caller.TenantId), detail));
        var result = ApiKeyPolicyViews.View(installation, policy);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Policy = result };
    }
}
