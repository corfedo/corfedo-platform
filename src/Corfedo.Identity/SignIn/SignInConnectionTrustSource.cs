using System.Collections.Frozen;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Security;
using Corfedo.Runtime.Snapshots;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.SignIn;

/// <summary>
/// A sign-in connection's OIDC trust: the working configuration serves sign-in while the connection is enabled, the candidate serves test
/// sign-ins.
/// </summary>
public sealed record SignInConnectionTrust
{
    public required Guid ConnectionId { get; init; }
    public required Guid TenantId { get; init; }
    public required SignInConnectionState State { get; init; }
    public OidcTrustConfiguration? Working { get; init; }
    public OidcTrustConfiguration? Candidate { get; init; }
}

/// <summary>Loads sign-in connection trust by connection ID. A value depends on its connection's configuration announcements.</summary>
public sealed class SignInConnectionTrustSource(DbContextOptions<CorfedoDbContext> database, SecretEncryption encryption) : ISnapshotSource<Guid, SignInConnectionTrust>
{
    // The records, their strings and the decrypted secrets.
    private const long TrustBytes = 4096;

    public static string Name => "SignInConnectionTrust";
    public static IReadOnlySet<ChangeKind> Kinds { get; } = FrozenSet.Create(ChangeKind.ConnectionConfiguration);

    public async Task<SignInConnectionTrust?> LoadAsync(Guid connectionId, long maximumBytes, CancellationToken cancellationToken)
    {
        await using var db = new CorfedoDbContext(database, new DatabaseAccessScope { Kind = DatabaseAccessKind.Identity });
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
        var connection = await db.AcrossTenants(db.SignInConnections).AsNoTracking()
            .SingleOrDefaultAsync(x => x.ConnectionId == connectionId, cancellationToken);
        if (connection is null) return null;
        var revisions = await db.AcrossTenants(db.SignInConnectionRevisions).AsNoTracking()
            .Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connectionId
                && (x.Revision == connection.WorkingRevision || x.Revision == connection.CandidateRevision)).ToListAsync(cancellationToken);
        async Task<OidcTrustConfiguration?> Read(long? revision) => revisions.SingleOrDefault(x => x.Revision == revision) is { } row
            ? await OidcTrustConfiguration.ReadAsync(db, encryption, connection.Name, row, cancellationToken) : null;
        var trust = new SignInConnectionTrust
        {
            ConnectionId = connectionId, TenantId = connection.TenantId, State = connection.State,
            Working = await Read(connection.WorkingRevision), Candidate = await Read(connection.CandidateRevision)
        };
        await transaction.CommitAsync(cancellationToken);
        return trust;
    }

    public long Size(SignInConnectionTrust value) => TrustBytes;

    public void Tags(Guid connectionId, SignInConnectionTrust value, ICollection<SnapshotTag> tags) => tags.Add(Connection(connectionId));

    public void Changed(ChangeFeedRow row, ICollection<SnapshotTag> tags)
    {
        if (row.Kind == ChangeKind.ConnectionConfiguration && Guid.TryParse(row.Key, out var connection)) tags.Add(Connection(connection));
    }

    public bool MayAffectLoading(Guid connectionId, ChangeFeedRow row) =>
        row.Kind == ChangeKind.ConnectionConfiguration && Guid.TryParse(row.Key, out var connection) && connection == connectionId;

    public Task<SnapshotRefresh<SignInConnectionTrust>?> RefreshAsync(Guid connectionId, SignInConnectionTrust current, IReadOnlyList<ChangeFeedRow> rows,
        CancellationToken cancellationToken) => Task.FromResult<SnapshotRefresh<SignInConnectionTrust>?>(null);

    private static SnapshotTag Connection(Guid connection) => new(ChangeKind.ConnectionConfiguration, null, connection.ToString());
}
