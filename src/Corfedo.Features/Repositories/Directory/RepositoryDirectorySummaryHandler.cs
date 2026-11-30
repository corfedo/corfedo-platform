using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.State;

namespace Corfedo.Features.Repositories.Directory;

/// <summary>
/// Counts the repositories of the directory per status, per state of a current build that is not the published one, and those gone from their
/// forge: the identifiable repositories from the authorization snapshot, with statuses from build, publication and reconciliation records.
/// </summary>
public sealed class RepositoryDirectorySummaryHandler(CorfedoDbContext db, ReadAuthority reader, ReadAdmission admission, ReadExecutionOptions limits,
    ICurrentActor caller) : IOperationHandler<SummarizeRepositoryDirectoryRequest, SummarizeRepositoryDirectoryResponse>
{
    public async ValueTask<SummarizeRepositoryDirectoryResponse> Handle(SummarizeRepositoryDirectoryRequest request, CancellationToken ct)
    {
        using var budget = new ReadBudget(limits, null, null, ct);
        using var place = await admission.EnterAsync(caller.TenantId, caller.ActorId, budget);
        try
        {
            var (_, identifiable) = await reader.ReadPermittedAsync(budget.Token, RepositoryPermissions.MetadataRead);
            var counts = await RepositoryDirectoryStatus.CountAsync(db, caller.TenantId, [.. identifiable.RepositoryIds], budget.Token);
            budget.Check();
            // A repository deleted after the snapshot was taken has no status row and is not counted.
            var present = counts.Where(x => x.Status != RepositoryDirectoryStatus.GoneStatus).ToArray();
            return new()
            {
                Total = present.Sum(x => x.Repositories),
                Statuses = present.GroupBy(x => x.Status).OrderBy(x => x.Key)
                    .Select(x => new RepositoryStatusCount { Status = (RepositoryStatus)x.Key, Repositories = x.Sum(y => y.Repositories) }).ToArray(),
                Builds = present.Where(x => x.Build is not null).GroupBy(x => x.Build!.Value).OrderBy(x => x.Key)
                    .Select(x => new RepositoryBuildCount { State = (RepositoryBuildState)x.Key, Repositories = x.Sum(y => y.Repositories) }).ToArray(),
                IndexingOff = present.Where(x => !x.IndexingEnabled).Sum(x => x.Repositories),
                Gone = counts.Where(x => x.Status == RepositoryDirectoryStatus.GoneStatus).Sum(x => x.Repositories)
            };
        }
        catch (OperationCanceledException)
        {
            budget.Check();
            throw;
        }
    }
}
