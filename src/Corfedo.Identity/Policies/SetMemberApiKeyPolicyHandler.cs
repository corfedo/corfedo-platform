using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.Policies;

public sealed class SetMemberApiKeyPolicyHandler(CorfedoDbContext db, IApplicationAccess authorization,
    ICurrentActor caller, AuditLog audit, AuditSource source) : IOperationHandler<SetMemberApiKeyPolicyRequest, SetMemberApiKeyPolicyResponse>
{
    public async ValueTask<SetMemberApiKeyPolicyResponse> Handle(SetMemberApiKeyPolicyRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var access = await TenantAccessLock.AcquireAsync(db, caller.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        if (access is null || access.Revision != request.ExpectedAccessRevision)
            throw new OperationFailure(FailureCode.RevisionChanged, "Tenant access changed. Reload before editing the API-key policy.");
        var member = await db.Memberships.SingleOrDefaultAsync(x => x.ActorId == request.ActorId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The tenant member does not exist.");
        if (!await db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking()
            .AnyAsync(x => x.ActorId == member.ActorId && x.Kind == ActorKind.User, cancellationToken))
            throw new OperationFailure(FailureCode.InvalidArgument, "Personal API-key overrides require a user actor.");
        if (member.PersonalApiKeys != (MemberApiKeyPolicy)request.PersonalApiKeys)
        {
            var previous = member.PersonalApiKeys;
            member.PersonalApiKeys = (MemberApiKeyPolicy)request.PersonalApiKeys;
            access.Revision = checked(access.Revision + 1);
            ChangeFeed.Record(db, ChangeKind.MemberAccess, caller.TenantId, member.ActorId, access.Revision);
            audit.Append(db, source, AuditActions.MemberApiKeyPolicyChanged.For(AuditRef.Actor(member.ActorId),
                new() { From = AuditNames.Of(previous), To = AuditNames.Of(member.PersonalApiKeys) }));
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new() { ActorId = member.ActorId, PersonalApiKeys = request.PersonalApiKeys, AccessRevision = access.Revision };
    }
}
