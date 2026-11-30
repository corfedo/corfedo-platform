using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Corfedo.Identity.Tests.Fixtures;

/// <summary>Fails a selected framework write, including manager saves reported as false.</summary>
internal sealed class FailingWrites(Func<object, bool> selects, int failOn = 1) : SaveChangesInterceptor
{
    public bool Enabled { get; set; }
    public bool Fired { get; private set; }
    private int _matches;
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (Enabled && data.Context!.ChangeTracker.Entries().Any(x => x.State == EntityState.Modified && selects(x.Entity)) && ++_matches == failOn)
        {
            Fired = true;
            throw new DbUpdateConcurrencyException("injected failed framework write");
        }
        return base.SavingChangesAsync(data, result, cancellationToken);
    }
}
