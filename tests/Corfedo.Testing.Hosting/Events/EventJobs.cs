using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Testing.Processes;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Testing.Hosting.Events;

/// <summary>
/// Events published as a test process's operations publish them, and the jobs of a subscription, read from Corfedo Work's job table, which has
/// no read of jobs without a subject: those waiting for a process that runs the subscription, and every job published to it.
/// </summary>
public static class EventJobs
{
    /// <summary>Publishes <paramref name="message"/> with the publish of <paramref name="services"/>, in a transaction of <paramref name="db"/>.</summary>
    public static async Task PublishAsync<TEvent>(IServiceProvider services, CorfedoDbContext db, TEvent message, CancellationToken cancellationToken = default)
        where TEvent : class, IEvent
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await services.GetRequiredService<PlatformEvents>().PublishAsync(db, message, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Pauses <paramref name="subscriptions"/> with the job operations of <paramref name="services"/>, so the processes that run them claim none
    /// of their jobs and a test observes or delivers the published events itself.
    /// </summary>
    public static async Task PauseAsync(IServiceProvider services, CorfedoDbContext db, params JobDefinition[] subscriptions)
    {
        var jobs = services.GetRequiredService<JobOperations>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        foreach (var subscription in subscriptions) await jobs.PauseAsync(db.Database.WorkTransaction(), subscription);
        await transaction.CommitAsync();
    }

    /// <summary>
    /// Waits until <paramref name="subscription"/> has <paramref name="count"/> outstanding jobs, removes them and returns their events, oldest
    /// first. For a test process that does not run the subscription.
    /// </summary>
    public static async Task<TEvent[]> TakeAsync<TEvent>(ForgeTestFixture forge, JobDefinition<TEvent> subscription, int count) where TEvent : class, IEvent
    {
        var codec = EventCodec.For<TEvent>();
        Job[] jobs = [];
        await Eventual.UntilAsync(async () =>
        {
            await using var db = forge.Identity.SystemDb();
            jobs = await db.Database.SqlQuery<Job>($"""
                SELECT id AS "Id", args AS "Args", args_version AS "Version" FROM work.jobs
                WHERE definition = {subscription.Key} AND outcome IS NULL ORDER BY created_at, id
                """).ToArrayAsync();
            return jobs.Length >= count;
        }, $"{count} outstanding jobs of {subscription.Key}");
        var ids = jobs.Select(x => x.Id).ToArray();
        await using (var db = forge.Identity.SystemDb())
            await db.Database.ExecuteSqlAsync($"DELETE FROM work.jobs WHERE id = ANY({ids})");
        return jobs.Select(x => codec.Read(x.Args, x.Version)).ToArray();
    }

    /// <summary>The events of the jobs published to <paramref name="subscription"/>, outstanding or ended, oldest first.</summary>
    public static async Task<TEvent[]> EventsAsync<TEvent>(DbContext db, JobDefinition<TEvent> subscription, CancellationToken cancellationToken = default)
        where TEvent : class, IEvent
    {
        var codec = EventCodec.For<TEvent>();
        var jobs = await db.Database.SqlQuery<Job>($"""
            SELECT id AS "Id", args AS "Args", args_version AS "Version" FROM work.jobs WHERE definition = {subscription.Key} ORDER BY created_at, id
            """).ToArrayAsync(cancellationToken);
        return jobs.Select(x => codec.Read(x.Args, x.Version)).ToArray();
    }

    /// <summary>The jobs published to <paramref name="subscription"/>, outstanding or ended.</summary>
    public static Task<int> PublishedAsync(DbContext db, JobDefinition subscription, CancellationToken cancellationToken = default) =>
        db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM work.jobs WHERE definition = {subscription.Key}").SingleAsync(cancellationToken);

    private sealed record Job
    {
        public required Guid Id { get; init; }
        public required byte[] Args { get; init; }
        public required int Version { get; init; }
    }
}
