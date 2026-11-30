using System.Data;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Runtime.Paging;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.ServiceAccounts;

public sealed class ListServiceAccountsHandler(CorfedoDbContext db)
    : IOperationHandler<ListServiceAccountsRequest, ListServiceAccountsResponse>, IOperationHandler<GetServiceAccountRequest, GetServiceAccountResponse>
{
    private const string Listing = "service-accounts";

    public async ValueTask<GetServiceAccountResponse> Handle(GetServiceAccountRequest request, CancellationToken cancellationToken) => new()
    {
        ServiceAccount = await ServiceAccountViews.Query(db).SingleOrDefaultAsync(x => x.ActorId == request.ActorId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The service account does not exist.")
    };

    public async ValueTask<ListServiceAccountsResponse> Handle(ListServiceAccountsRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var after = KeysetPosition<Guid>.ReadUnkeyed(request.Cursor, Listing, "");
        var rows = await ServiceAccountViews.Query(db).Where(x => after == null || x.ActorId.CompareTo(after.Id) > 0)
            .OrderBy(x => x.ActorId).Take(request.Limit + 1).ToArrayAsync(cancellationToken);
        var page = rows.Take(request.Limit).ToArray();
        await transaction.CommitAsync(cancellationToken);
        return new() { ServiceAccounts = Array.AsReadOnly(page),
            NextCursor = rows.Length > request.Limit ? KeysetPosition<Guid>.WriteUnkeyed(page[^1].ActorId, Listing, "") : null };
    }
}
