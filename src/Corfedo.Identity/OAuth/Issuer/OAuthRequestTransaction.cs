using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OpenIddict.EntityFrameworkCore.Models;

namespace Corfedo.Identity.OAuth.Issuer;

/// <summary>
/// Test-owned seams around the pipeline's decisive points. Production registers none; the pipeline never retries.
/// </summary>
public interface IOAuthPipelineObserver
{
    ValueTask BeforeLockAsync() => ValueTask.CompletedTask;
    ValueTask AfterLockAsync() => ValueTask.CompletedTask;
    ValueTask BeforeReplayRevocationAsync(CancellationToken aborted) => ValueTask.CompletedTask;
    ValueTask BeforeCommitAsync(bool success, CancellationToken aborted) => ValueTask.CompletedTask;
    ValueTask AfterCommitAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Owns one OAuth request's database transaction. Issuance commits before any response is written; a failure before
/// commit rolls everything back when the request scope ends. Never retried: the outcome of a failed commit is unknown.
/// </summary>
public sealed class OAuthRequestTransaction(CorfedoDbContext db, OAuthSettings options)
{
    private IDbContextTransaction? _transaction;

    public CorfedoDbContext Db { get; } = db;
    public Guid? LockedAuthorizationId { get; private set; }

    /// <summary>
    /// Set when the framework revoked the locked authorization, valid until then, in this request: its replay handling of a code or refresh
    /// token presented again.
    /// </summary>
    public bool FrameworkRevokedLockedAuthorization { get; private set; }

    /// <summary>
    /// The first framework write in this request that failed. The framework logs such a failure and continues, so the request must not
    /// commit what it wrote.
    /// </summary>
    public OperationFailure? FrameworkWriteFailure { get; private set; }

    public async Task BeginAsync(CancellationToken cancellationToken)
    {
        if (Db.Database.CurrentTransaction is null) _transaction = await Db.Database.BeginTransactionAsync(cancellationToken);
    }

    /// <summary>
    /// Serializes every mutation of one authorization on its parent row and makes the request see current state.
    /// Codes and refresh tokens tracked before the lock are reloaded; otherwise identity resolution would keep
    /// their pre-lock status. Returns false when the authorization is absent or no longer valid.
    /// </summary>
    public async Task<bool> LockAuthorizationAsync(Guid authorizationId, CancellationToken cancellationToken)
    {
        await BeginAsync(cancellationToken);
        await LimitLockWaitAsync(cancellationToken);
        var locked = await Db.Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>()
            .FromSqlInterpolated($"SELECT * FROM oauth.authorizations WHERE \"Id\" = {authorizationId} FOR UPDATE")
            .AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        LockedAuthorizationId = authorizationId;
        foreach (var entry in Db.ChangeTracker.Entries().Where(x => x.State == EntityState.Unchanged).ToList())
            await entry.ReloadAsync(cancellationToken);
        return locked is { Status: OpenIddict.Abstractions.OpenIddictConstants.Statuses.Valid };
    }

    /// <summary>Bounds waits on competing issuance or revocation for the rest of the transaction.</summary>
    public async Task LimitLockWaitAsync(CancellationToken cancellationToken)
    {
        var milliseconds = ((int)options.LockTimeout.TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture) + "ms";
        await Db.Database.ExecuteSqlInterpolatedAsync($"SELECT set_config('lock_timeout', {milliseconds}, true)", cancellationToken);
    }

    /// <summary>Whether the transaction this request began is open. Other work in the same scope runs in its own transactions.</summary>
    public bool InTransaction => _transaction is not null && Db.Database.CurrentTransaction == _transaction;

    /// <summary>Notes a framework revocation of an authorization that was valid; only the locked one in an open request transaction counts.</summary>
    internal void NoteFrameworkRevocation(Guid authorizationId)
    {
        if (InTransaction && authorizationId == LockedAuthorizationId) FrameworkRevokedLockedAuthorization = true;
    }

    /// <summary>Notes a failed framework write; it fails the request only when it happened in an open request transaction.</summary>
    internal void NoteFrameworkWriteFailure(string message, Exception? cause = null)
    {
        if (InTransaction) FrameworkWriteFailure ??= cause is null ? new(FailureCode.Unavailable, message) : new(FailureCode.Unavailable, message, cause);
    }

    public async Task SaveAsync()
    {
        using var timeout = new CancellationTokenSource(options.CommitTimeout);
        await Db.SaveChangesAsync(timeout.Token);
    }

    public async Task CommitTransactionAsync()
    {
        using var timeout = new CancellationTokenSource(options.CommitTimeout);
        await Db.Database.CurrentTransaction!.CommitAsync(timeout.Token);
    }
}
