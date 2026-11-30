using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Corfedo.Testing.Postgres;

public sealed class InjectedCommitFailure : Exception;

/// <summary>
/// Fails the transaction of a save after <paramref name="observe"/> has read its uncommitted state. <paramref name="when"/> selects the save;
/// without it, the faulted save is one that writes tracked rows within an operation invocation or HTTP request
/// (<see cref="DatabaseCommandCapture.RequestActive"/>), so the saves of a composed process's background services pass.
/// </summary>
public sealed class RollbackAfterSave(Func<CorfedoDbContext, CancellationToken, Task> observe,
    Func<CorfedoDbContext, bool>? when = null) : SaveChangesInterceptor
{
    public bool Observed { get; private set; }
    public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result, CancellationToken cancellationToken = default)
    {
        var db = data.Context as CorfedoDbContext ?? throw new InvalidOperationException("Fault injection requires the product context.");
        // Without a predicate, saves outside an invocation or request, and saves that write no tracked rows, are not the faulted change. A
        // predicate selects the save itself: an operation may write only through SQL in its transaction, which the result omits.
        if (when is null && (result == 0 || !DatabaseCommandCapture.RequestActive)) return result;
        if (when is not null && !when(db)) return result;
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Fault injection requires the operation transaction.");
        await observe(db, cancellationToken);
        Observed = true;
        throw new InjectedCommitFailure();
    }
}
