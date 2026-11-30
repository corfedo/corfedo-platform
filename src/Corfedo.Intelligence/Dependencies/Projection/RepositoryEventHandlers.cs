using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Work;

namespace Corfedo.Intelligence.Dependencies.Projection;

/// <summary>
/// Requests dependency projection of a repository after one of its builds was accepted or published. The projection run
/// requests the vulnerability analysis and package directory update that the serving build needs. Invoked for the tenant of
/// the event, bound to it.
/// </summary>
[Operation("intelligence.repository_projection.request", PlatformRole.Worker)]
public sealed record RequestRepositoryProjection : ITenantSystemOperation<bool>
{
    public required Guid TenantId { get; init; }
    public required long RepositoryId { get; init; }
}

/// <summary>Cancels the outstanding dependency projection of a repository whose deletion was requested.</summary>
[Operation("intelligence.repository_projection.cancel", PlatformRole.Worker)]
public sealed record CancelRepositoryProjection : ITenantSystemOperation<bool>
{
    public required Guid TenantId { get; init; }
    public required long RepositoryId { get; init; }
}

// The checkpoint and publication rows are the durable intent; these requests only schedule runs.
public sealed class RequestRepositoryProjectionHandler(CorfedoDbContext db, JobOperations jobs) : IOperationHandler<RequestRepositoryProjection, bool>
{
    public async ValueTask<bool> Handle(RequestRepositoryProjection request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await DependencyProjection.RequestAsync(db, jobs, request.TenantId, request.RepositoryId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}

public sealed class CancelRepositoryProjectionHandler(CorfedoDbContext db, JobOperations jobs) : IOperationHandler<CancelRepositoryProjection, bool>
{
    public async ValueTask<bool> Handle(CancelRepositoryProjection request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await DependencyProjection.CancelAsync(db, jobs, request.TenantId, request.RepositoryId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
