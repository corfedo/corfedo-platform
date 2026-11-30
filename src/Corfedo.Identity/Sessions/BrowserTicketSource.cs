using System.Collections.Frozen;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Snapshots;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.Sessions;

/// <summary>A stored browser ticket: the protected ticket bytes, the session it is bound to and its expiry. The bytes are never modified.</summary>
public sealed record StoredBrowserTicket
{
    public required byte[] ProtectedTicket { get; init; }
    public required Guid SessionId { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>
/// Loads browser tickets by the hash of their handle. A value depends on its session, whose announcement every ticket renewal and
/// removal records.
/// </summary>
public sealed class BrowserTicketSource(DbContextOptions<CorfedoDbContext> database) : ISnapshotSource<string, StoredBrowserTicket>
{
    // The record, the hash key and store bookkeeping, beyond the ticket bytes.
    private const long TicketBytes = 384;

    private static readonly Func<CorfedoDbContext, string, CancellationToken, Task<StoredBrowserTicket?>> Read = EF.CompileAsyncQuery(
        (CorfedoDbContext db, string hash, CancellationToken ct) => db.BrowserTickets.AsNoTracking().Where(x => x.TicketHash == hash)
            .Select(x => new StoredBrowserTicket { ProtectedTicket = x.ProtectedTicket, SessionId = x.SessionId, ExpiresAt = x.ExpiresAt })
            .SingleOrDefault());

    public static string Name => "BrowserTicket";
    public static IReadOnlySet<ChangeKind> Kinds { get; } = FrozenSet.Create(ChangeKind.SessionSecurity);

    public async Task<StoredBrowserTicket?> LoadAsync(string hash, long maximumBytes, CancellationToken cancellationToken)
    {
        await using var db = new CorfedoDbContext(database, new DatabaseAccessScope { Kind = DatabaseAccessKind.System });
        return await Read(db, hash, cancellationToken);
    }

    public long Size(StoredBrowserTicket value) => TicketBytes + value.ProtectedTicket.Length;

    public void Tags(string hash, StoredBrowserTicket value, ICollection<SnapshotTag> tags) => tags.Add(BrowserSessionSource.Session(value.SessionId));

    public void Changed(ChangeFeedRow row, ICollection<SnapshotTag> tags)
    {
        if (row.Kind == ChangeKind.SessionSecurity && Guid.TryParse(row.Key, out var session)) tags.Add(BrowserSessionSource.Session(session));
    }

    // A load does not know its session until it finishes.
    public bool MayAffectLoading(string hash, ChangeFeedRow row) => row.Kind == ChangeKind.SessionSecurity;

    public Task<SnapshotRefresh<StoredBrowserTicket>?> RefreshAsync(string hash, StoredBrowserTicket current, IReadOnlyList<ChangeFeedRow> rows,
        CancellationToken cancellationToken) => Task.FromResult<SnapshotRefresh<StoredBrowserTicket>?>(null);
}
