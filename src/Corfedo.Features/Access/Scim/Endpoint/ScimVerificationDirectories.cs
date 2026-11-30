using System.Collections.Frozen;
using System.Security.Cryptography;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Snapshots;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Scim.Endpoint;

/// <summary>
/// What the SCIM endpoint checks before it invokes an operation for a request on a workspace's host: whether the workspace is active, and the
/// working credentials of each of its directories that is not detached.
/// </summary>
public sealed record ScimVerificationWorkspace
{
    public required bool Active { get; init; }
    /// <summary>The credentials of each directory that were working when the value was loaded; an expiry is evaluated per request.</summary>
    public required FrozenDictionary<Guid, ScimVerificationCredential[]> Directories { get; init; }

    /// <summary>
    /// Whether a request for <paramref name="directoryId"/> with a token of <paramref name="hash"/> may proceed: the workspace is active, the
    /// directory is one of its directories, and a working credential of it has the hash, compared in constant time with each of them.
    /// </summary>
    public bool Accepts(Guid directoryId, ReadOnlySpan<byte> hash, DateTimeOffset now)
    {
        if (!Directories.TryGetValue(directoryId, out var credentials)) return false;
        var matched = false;
        foreach (var credential in credentials)
            matched |= CryptographicOperations.FixedTimeEquals(credential.Hash, hash) && (credential.ExpiresAt is not { } expires || expires > now);
        return matched && Active;
    }

    public override string ToString() => $"{nameof(ScimVerificationWorkspace)} ({Directories.Count} directories)";
}

public sealed record ScimVerificationCredential
{
    /// <summary>The SHA-256 hash of the credential's token.</summary>
    public required byte[] Hash { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
}

/// <summary>
/// Loads a workspace's verification state by tenant ID for the SCIM endpoint, which resolves the tenant from the request host, so a request
/// for a directory the workspace does not have is refused from the held value. A value depends on the announcements of the workspace's
/// directories (<see cref="ChangeKind.ScimDirectory"/>: their state and credentials) and of the workspace (<see cref="ChangeKind.TenantAccess"/>:
/// suspension).
/// </summary>
public sealed class ScimVerificationSource(DbContextOptions<CorfedoDbContext> database, TimeProvider time) : ISnapshotSource<Guid, ScimVerificationWorkspace>
{
    // The record, its dictionary and bookkeeping; each directory adds an entry and its array, each credential its hash and expiry.
    private const long WorkspaceBytes = 256, DirectoryBytes = 96, CredentialBytes = 96;

    public static string Name => "ScimVerificationWorkspace";
    public static IReadOnlySet<ChangeKind> Kinds { get; } = FrozenSet.Create(ChangeKind.ScimDirectory, ChangeKind.TenantAccess);

    public async Task<ScimVerificationWorkspace?> LoadAsync(Guid tenantId, long maximumBytes, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var db = new CorfedoDbContext(database, new DatabaseAccessScope { Kind = DatabaseAccessKind.System });
        var directories = db.AcrossTenants(db.ScimDirectories);
        var credentials = db.AcrossTenants(db.ScimDirectoryCredentials);
        // One statement, so the workspace, its directories and their credentials come from one snapshot.
        var found = await (
            from tenant in db.AcrossTenants(db.Tenants)
            where tenant.TenantId == tenantId
            select new
            {
                tenant.State,
                Directories = directories.Where(x => x.TenantId == tenant.TenantId && x.State != ScimDirectoryState.Detached).Select(directory => new
                {
                    directory.DirectoryId,
                    Credentials = credentials.Where(x => x.DirectoryId == directory.DirectoryId && x.RevokedAt == null && (x.ExpiresAt == null || x.ExpiresAt > now))
                        .Select(x => new { x.Hash, x.ExpiresAt }).ToList()
                }).ToList()
            }).AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (found is null) return null;
        return new()
        {
            Active = found.State == TenantState.Active,
            Directories = found.Directories.ToFrozenDictionary(x => x.DirectoryId,
                x => x.Credentials.Select(credential => new ScimVerificationCredential { Hash = credential.Hash, ExpiresAt = credential.ExpiresAt }).ToArray())
        };
    }

    public long Size(ScimVerificationWorkspace value) =>
        WorkspaceBytes + value.Directories.Values.Sum(credentials => DirectoryBytes + CredentialBytes * credentials.Length);

    public void Tags(Guid tenantId, ScimVerificationWorkspace value, ICollection<SnapshotTag> tags)
    {
        tags.Add(Directories(tenantId));
        tags.Add(Tenant(tenantId));
    }

    public void Changed(ChangeFeedRow row, ICollection<SnapshotTag> tags)
    {
        if (row.TenantId is not { } tenant || !Kinds.Contains(row.Kind)) return;
        tags.Add(row.Kind == ChangeKind.ScimDirectory ? Directories(tenant) : Tenant(tenant));
    }

    public bool MayAffectLoading(Guid tenantId, ChangeFeedRow row) => Kinds.Contains(row.Kind) && row.TenantId == tenantId;

    public Task<SnapshotRefresh<ScimVerificationWorkspace>?> RefreshAsync(Guid tenantId, ScimVerificationWorkspace current,
        IReadOnlyList<ChangeFeedRow> rows, CancellationToken cancellationToken) => Task.FromResult<SnapshotRefresh<ScimVerificationWorkspace>?>(null);

    private static SnapshotTag Directories(Guid tenant) => new(ChangeKind.ScimDirectory, tenant, null);

    private static SnapshotTag Tenant(Guid tenant) => new(ChangeKind.TenantAccess, tenant, null);
}
