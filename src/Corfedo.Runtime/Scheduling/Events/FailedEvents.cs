using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Work;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Corfedo.Runtime.Scheduling.Events;

/// <summary>
/// The failed jobs of the listed subscriptions, which Corfedo Work keeps until an operator handles them: counted per subscription, listed per
/// subscription newest first with a cursor that pages across invocations, rerun with fresh attempts or discarded, by job id.
/// </summary>
public sealed class FailedEvents(EventSubscriptions subscriptions, JobOperations jobs)
{
    /// <summary>The failed jobs of every subscription, keyed by subscription; zero for one with none. Reads every kept failed job.</summary>
    public ValueTask<IReadOnlyDictionary<string, long>> CountAsync(CancellationToken cancellationToken) =>
        jobs.CountFailedAsync(subscriptions.All.Select(x => x.Definition), cancellationToken);

    public ValueTask<FailedJobPage> ListAsync(string subscription, int limit, FailedJobCursor? after, CancellationToken cancellationToken) =>
        jobs.GetFailedAsync(Definition(subscription), limit, after, cancellationToken);

    public ValueTask<IReadOnlyList<RerunResult>> RerunAsync(string subscription, IEnumerable<JobId> ids, CancellationToken cancellationToken) =>
        jobs.RerunManyAsync(Definition(subscription), ids, cancellationToken);

    public ValueTask<IReadOnlyList<DiscardResult>> DiscardAsync(string subscription, IEnumerable<JobId> ids, CancellationToken cancellationToken) =>
        jobs.DiscardManyAsync(Definition(subscription), ids, cancellationToken);

    private JobDefinition Definition(string subscription) => subscriptions.Find(subscription)
        ?? throw new OperationFailure(FailureCode.InvalidArgument, $"{subscription} is not a subscription of this release.");

    /// <summary>
    /// The failed events of the database at <paramref name="connection"/> for a host command: Corfedo Work's store over its own pool, with every
    /// subscription definition registered for its actions, without a Corfedo Work host.
    /// </summary>
    public static ServiceProvider Open(DatabaseLogin connection, EventSubscriptions subscriptions)
    {
        var services = new ServiceCollection().AddSingleton(TimeProvider.System).AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
            .AddSingleton(new DatabaseConnections { Corfedo = connection }).AddSingleton(new DatabaseBudgetOptions()).AddSingleton<DatabasePools>()
            .AddSingleton(subscriptions).AddSingleton<FailedEvents>();
        DurableWork.AddStore(services);
        foreach (var subscription in subscriptions.All) subscription.Register(services);
        return services.BuildServiceProvider();
    }
}

/// <summary>
/// Reports, under <c>failedEvents</c>, how many subscription jobs failed and wait for an operator, as last read: the count reads every kept
/// failed job, so it is read every <see cref="Interval"/> and never per probe. Null before the first read and while the count cannot be read;
/// failed events leave the process ready.
/// </summary>
public sealed class FailedEventCount(FailedEvents events, ILogger<FailedEventCount> logger) : StartedBackgroundService, IReadinessContribution
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    // The last count, boxed so a probe reads it whole; null when unknown.
    private object? _count;

    public ValueTask<ReadinessResult> ReadAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(new ReadinessResult { Name = "failedEvents", Detail = Volatile.Read(ref _count) });

    protected override async Task RunAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                Volatile.Write(ref _count, (object)(await events.CountAsync(stoppingToken)).Values.Sum());
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                Volatile.Write(ref _count, (object?)null);
                logger.LogWarning(error, "The failed event count could not be read.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
