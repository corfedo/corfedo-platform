using System.Runtime.CompilerServices;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.System;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Corfedo.Runtime.Changes;

/// <summary>
/// Wakes every process's change feed listener (<see cref="ChangeFeedListener"/>) when change feed rows commit. A save that adds rows sends one
/// Corfedo Work signal on <see cref="Topic"/>: inside the context's transaction it is sent once that transaction commits and never after a
/// rollback; a save without one has committed when it returns, so the signal is sent at once. The signal carries no data, and listeners also
/// poll, so a lost signal only delays delivery to the next poll. Every product database context gets it through its options
/// (<see cref="Apply"/>), so no writer of the feed has to send it.
/// </summary>
public sealed class ChangeFeedSignals(IWorkSignals signals) : SaveChangesInterceptor
{
    /// <summary>The topic of committed change feed rows; its key is always empty.</summary>
    public static readonly SignalTopic Topic = new("system.change_feed");

    private static readonly object Adding = new();
    private readonly ConditionalWeakTable<DbContext, object> _adding = [];

    /// <summary><paramref name="options"/> with this interceptor.</summary>
    public DbContextOptions<CorfedoDbContext> Apply(DbContextOptions<CorfedoDbContext> options) =>
        new DbContextOptionsBuilder<CorfedoDbContext>(options).AddInterceptors(this).Options;

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Collect(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Collect(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        SendAsync(eventData.Context, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        return result;
    }

    public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        await SendAsync(eventData.Context, cancellationToken);
        return result;
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData) => Forget(eventData.Context);

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Forget(eventData.Context);
        return Task.CompletedTask;
    }

    public override void SaveChangesCanceled(DbContextEventData eventData) => Forget(eventData.Context);

    public override Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        Forget(eventData.Context);
        return Task.CompletedTask;
    }

    // The save accepts its changes before SavedChanges runs, so the added rows are found before it.
    private void Collect(DbContext? context)
    {
        if (context is null) return;
        if (context.ChangeTracker.Entries<ChangeFeedEntry>().Any(x => x.State == EntityState.Added)) _adding.AddOrUpdate(context, Adding);
        else _adding.Remove(context);
    }

    private async ValueTask SendAsync(DbContext? context, CancellationToken cancellationToken)
    {
        if (context is null || !_adding.Remove(context)) return;
        await (context.Database.CurrentTransaction is null
            ? signals.SendAsync(Topic, "", cancellationToken)
            : signals.SendAsync(context.Database.WorkTransaction(), Topic, "", cancellationToken));
    }

    private void Forget(DbContext? context)
    {
        if (context is not null) _adding.Remove(context);
    }
}
