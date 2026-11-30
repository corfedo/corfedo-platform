using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Work;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Corfedo.Runtime.Scheduling.Events;

/// <summary>A subscriber's handling of one event; safe to repeat, since a retried or rerun job delivers the event again.</summary>
public interface IEventHandler<in TEvent> where TEvent : class, IEvent
{
    ValueTask HandleAsync(TEvent message, CancellationToken cancellationToken);
}

/// <summary>
/// Publishes events: <see cref="PublishAsync{TEvent}"/> requests one job of every subscription of the event's topic in the context's open
/// transaction, so the jobs commit with the change, and the commit wakes the processes that run them.
/// </summary>
public sealed class PlatformEvents(EventSubscriptions subscriptions, JobOperations jobs)
{
    public async ValueTask PublishAsync<TEvent>(CorfedoDbContext db, TEvent message, CancellationToken cancellationToken) where TEvent : class, IEvent
    {
        ArgumentNullException.ThrowIfNull(message);
        var transaction = db.Database.WorkTransaction();
        var options = new JobRequestOptions { Partition = PlatformJobs.Partition(message.TenantId) };
        foreach (var definition in subscriptions.For<TEvent>())
            await jobs.RequestAsync(transaction, definition, message, options: options, cancellationToken: cancellationToken);
    }
}

public static class PlatformSubscriptions
{
    /// <summary>Jobs of one subscription that a process runs at a time, unless the subscriber configures another capacity.</summary>
    public const int Capacity = 4;

    /// <summary>
    /// Runs the jobs of subscription <paramref name="definition"/> in this process with <typeparamref name="THandler"/>, resolved in the attempt's
    /// scope bound to the event's tenant, <see cref="Capacity"/> at a time. The definition must be the subscription list's own instance, so no
    /// subscription runs that publishers do not request. A transient failure (<see cref="TransientFailures.Is"/>) is retried on the
    /// subscription's backoff; any other failure ends the job as failed, kept until an operator reruns or discards it, with the failure code
    /// of an operation failure or the exception type as its reason.
    /// </summary>
    public static PlatformWork AddSubscription<TEvent, THandler>(this PlatformWork work, JobDefinition<TEvent> definition, Action<JobBuilder>? configure = null)
        where TEvent : class, IEvent
        where THandler : class, IEventHandler<TEvent>
    {
        if (work.Events?.Find(definition.Key) is not { } listed || !ReferenceEquals(listed, definition))
            throw new InvalidOperationException($"Subscription {definition.Key} is not in the application's subscription list; declare it with [Subscription].");
        work.Runs(definition.Key);
        work.Services.TryAddScoped<THandler>();
        work.Services.AddJob<TEvent>(definition, static async (message, run, services, cancellationToken) =>
        {
            services.GetRequiredService<InvocationContext>().BindSystem(run.Tenant());
            try
            {
                await services.GetRequiredService<THandler>().HandleAsync(message, cancellationToken);
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested && !TransientFailures.Is(error))
            {
                services.GetRequiredService<ILoggerFactory>().CreateLogger<THandler>()
                    .LogError(error, "Subscription {Subscription} failed job {Job}; it is kept until it is rerun or discarded.", run.Definition.Key, run.Id);
                return JobResult.Fail(error is OperationFailure failure ? failure.Code.ToString() : error.GetType().Name);
            }

            return JobResult.Completed;
        }, job =>
        {
            job.Capacity(Capacity);
            configure?.Invoke(job);
        });
        return work;
    }
}
