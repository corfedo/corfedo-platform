using System.Collections.Frozen;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Snapshots;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.Sessions;

/// <summary>A browser session with the actor and upstream connection state that admits it. <see cref="SessionAdmission"/> evaluates it.</summary>
public sealed record StoredBrowserSession
{
    public required Guid SessionId { get; init; }
    public required Guid ActorId { get; init; }
    public required Guid ConnectionId { get; init; }
    /// <summary>The workspace the session was created for.</summary>
    public required Guid TenantId { get; init; }
    public required long Revision { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset? RevokedAt { get; init; }
    /// <summary>The actor security revision the session was issued at.</summary>
    public required long ActorSecurityRevision { get; init; }
    public required long CurrentActorSecurityRevision { get; init; }
    public required ActorState ActorState { get; init; }
    public required ActorKind ActorKind { get; init; }
    public required bool ConnectionEnabled { get; init; }
    /// <summary>The connection's identity revision the session was created at.</summary>
    public required long IdentityRevision { get; init; }
    public required long CurrentIdentityRevision { get; init; }
    /// <summary>The membership credential revision the session records; null when it records none.</summary>
    public long? CredentialRevision { get; init; }
    /// <summary>The credential revision of the actor's membership in the session's workspace, removed or not; null without a membership.</summary>
    public long? CurrentCredentialRevision { get; init; }
    public DateTimeOffset? UpstreamAuthenticatedAt { get; init; }
    public string? UpstreamAcr { get; init; }
    public required IReadOnlyList<string> UpstreamAmr { get; init; }
}

/// <summary>
/// Loads browser sessions by session ID. A value depends on its session, its actor's security state and the actor's membership in the
/// session's workspace, whose access changes announce credential revisions; a change to sign-in connection configuration drops every value.
/// Expiry is evaluated per request, not by the store.
/// </summary>
public sealed class BrowserSessionSource(DbContextOptions<CorfedoDbContext> database) : ISnapshotSource<Guid, StoredBrowserSession>
{
    // The record, its strings and store bookkeeping.
    private const long SessionBytes = 512;

    public static string Name => "BrowserSession";
    public static IReadOnlySet<ChangeKind> Kinds { get; } = FrozenSet.Create(ChangeKind.SessionSecurity, ChangeKind.ActorSecurity,
        ChangeKind.ConnectionConfiguration, ChangeKind.MemberAccess);

    public async Task<StoredBrowserSession?> LoadAsync(Guid sessionId, long maximumBytes, CancellationToken cancellationToken)
    {
        await using var db = new CorfedoDbContext(database, new DatabaseAccessScope { Kind = DatabaseAccessKind.Identity });
        return await SessionAdmission.ReadSession(db, sessionId, cancellationToken);
    }

    public long Size(StoredBrowserSession value) =>
        SessionBytes + 2L * (value.UpstreamAcr?.Length ?? 0) + value.UpstreamAmr.Sum(x => 32L + 2 * x.Length);

    public void Tags(Guid sessionId, StoredBrowserSession value, ICollection<SnapshotTag> tags)
    {
        tags.Add(Session(sessionId));
        tags.Add(Actor(value.ActorId));
        tags.Add(Member(value.TenantId, value.ActorId));
    }

    public void Changed(ChangeFeedRow row, ICollection<SnapshotTag> tags)
    {
        switch (row.Kind)
        {
            case ChangeKind.SessionSecurity when Guid.TryParse(row.Key, out var session):
                tags.Add(Session(session));
                break;
            case ChangeKind.ActorSecurity when Guid.TryParse(row.Key, out var actor):
                tags.Add(Actor(actor));
                break;
            case ChangeKind.ConnectionConfiguration:
                tags.Add(SnapshotTag.All);
                break;
            case ChangeKind.MemberAccess when row.TenantId is { } tenant && Guid.TryParse(row.Key, out var member):
                tags.Add(Member(tenant, member));
                break;
        }
    }

    // A load knows its session but not its actor until it finishes.
    public bool MayAffectLoading(Guid sessionId, ChangeFeedRow row) =>
        row.Kind == ChangeKind.SessionSecurity && Guid.TryParse(row.Key, out var session) && session == sessionId
        || row.Kind is ChangeKind.ActorSecurity or ChangeKind.ConnectionConfiguration or ChangeKind.MemberAccess;

    public Task<SnapshotRefresh<StoredBrowserSession>?> RefreshAsync(Guid sessionId, StoredBrowserSession current, IReadOnlyList<ChangeFeedRow> rows,
        CancellationToken cancellationToken) => Task.FromResult<SnapshotRefresh<StoredBrowserSession>?>(null);

    internal static SnapshotTag Session(Guid session) => new(ChangeKind.SessionSecurity, null, session.ToString());

    private static SnapshotTag Actor(Guid actor) => new(ChangeKind.ActorSecurity, null, actor.ToString());

    private static SnapshotTag Member(Guid tenant, Guid actor) => new(ChangeKind.MemberAccess, tenant, actor.ToString());
}
