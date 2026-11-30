using System.Data;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Identity.ApiKeys;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.Policies;

public sealed class GetPersonalApiKeyPolicyHandler(CorfedoDbContext db,
    ICurrentActor caller, ApiKeyLimits installation) : IOperationHandler<GetPersonalApiKeyPolicyRequest, GetPersonalApiKeyPolicyResponse>
{
    public async ValueTask<GetPersonalApiKeyPolicyResponse> Handle(GetPersonalApiKeyPolicyRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        if (!await db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking()
            .AnyAsync(x => x.ActorId == caller.ActorId && x.Kind == ActorKind.User, cancellationToken))
            throw new OperationFailure(FailureCode.PermissionDenied, "Personal API-key policy requires a user actor.");
        var membership = await db.Memberships.AsNoTracking().SingleAsync(x => x.ActorId == caller.ActorId, cancellationToken);
        var policy = await db.ClientPolicies.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        var effective = ApiKeyPolicy.Effective(installation, policy, membership);
        await transaction.CommitAsync(cancellationToken);
        return new() { Policy = new() { Enabled = effective.PersonalKeysEnabled, DefaultLifetime = effective.PersonalDefaultLifetime,
            MaximumLifetime = effective.PersonalMaximumLifetime } };
    }
}
