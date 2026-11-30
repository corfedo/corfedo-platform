using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Runtime.Execution;
using Microsoft.EntityFrameworkCore;
using Corfedo.Work;

namespace Corfedo.Features.Search;

/// <summary>
/// Removes the actor's search history entries in every workspace that were last submitted up to the moment history was turned off. Listing
/// already hides them through the watermark of the actor's <see cref="Corfedo.Data.Entities.Catalog.SearchHistoryPreference"/>; this
/// removes the rows. Entries recorded after the actor turned history on again are later and stay. Repeating it removes nothing more.
/// </summary>
[Operation("search.history.purge", PlatformRole.Gateway)]
public sealed record PurgeSearchHistory : IInstallationOperation<Unit>
{
    public required Guid ActorId { get; init; }
    public required DateTimeOffset DisabledAt { get; init; }
}

public sealed class PurgeSearchHistoryHandler(CorfedoDbContext db) : IOperationHandler<PurgeSearchHistory, Unit>
{
    public async ValueTask<Unit> Handle(PurgeSearchHistory request, CancellationToken cancellationToken)
    {
        await db.AcrossTenants(db.SearchHistoryEntries).IgnoreQueryFilters([CorfedoQueryFilters.ActorPrivacy])
            .Where(x => x.ActorId == request.ActorId && x.LastSubmittedAt <= request.DisabledAt).ExecuteDeleteAsync(cancellationToken);
        return default;
    }
}

/// <summary>The arguments of an actor's history purge job: the actor and the moment history was turned off.</summary>
public sealed record PurgeActorSearchHistory
{
    public required Guid ActorId { get; init; }
    /// <summary>
    /// The actor's search history watermark: the database time of the change, taken under the actor's row lock that recording entries also
    /// takes, and stored in the actor's preference in the same transaction.
    /// </summary>
    public required DateTimeOffset DisabledAt { get; init; }
}

/// <summary>
/// The purge of the actor's entries in every workspace after the actor turned history off, as the Gateway's installation job with the actor as
/// its subject, requested in the transaction that turns history off (<see cref="RequestAsync"/>). A later request replaces the arguments of a
/// job that has not started, whose later time covers the earlier one, or follows the running one.
/// </summary>
public static class SearchHistoryPurge
{
    public const string ActorSubject = "actor";

    public static readonly JobDefinition<PurgeActorSearchHistory> Definition = JobDefinition.Create<PurgeActorSearchHistory>("search.history-purge",
        subject: ActorSubject, policy: new() { Attempts = 5, Backoff = Backoff.Exponential(TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(5)) });

    /// <summary>Requests the actor's purge job in the context's open transaction.</summary>
    public static async Task RequestAsync(CorfedoDbContext db, JobOperations jobs, Guid actorId, DateTimeOffset disabledAt, CancellationToken cancellationToken) =>
        await jobs.RequestAsync(db.Database.WorkTransaction(), Definition, new() { ActorId = actorId, DisabledAt = disabledAt },
            options: new() { Subject = Subject.Of(ActorSubject, actorId.ToString("D")) }, cancellationToken: cancellationToken);
}

public sealed class SearchHistoryPurgeExecutor(OperationInvoker destination) : IJobHandler<PurgeActorSearchHistory>
{
    public async ValueTask<JobDisposition> RunAsync(PurgeActorSearchHistory args, JobRun run, CancellationToken cancellationToken)
    {
        await destination.InvokeSystemAsync(new PurgeSearchHistory { ActorId = args.ActorId, DisabledAt = args.DisabledAt }, cancellationToken);
        return JobResult.Completed;
    }
}
