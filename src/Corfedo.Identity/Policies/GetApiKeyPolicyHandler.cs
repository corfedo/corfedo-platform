using System.Data;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Identity.ApiKeys;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.Policies;

public sealed class GetApiKeyPolicyHandler(CorfedoDbContext db, ApiKeyLimits installation)
    : IOperationHandler<GetApiKeyPolicyRequest, GetApiKeyPolicyResponse>
{
    public async ValueTask<GetApiKeyPolicyResponse> Handle(GetApiKeyPolicyRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var policy = await db.ClientPolicies.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        var result = ApiKeyPolicyViews.View(installation, policy);
        await transaction.CommitAsync(cancellationToken);
        return new() { Policy = result };
    }
}
