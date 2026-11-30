using System.Security.Cryptography;
using System.Transactions;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.Setup;

/// <summary>
/// Setup and recovery sessions on the authentication connection. Cookie values, hand-off codes and recovery capabilities are an ID and a
/// random token; rows store only SHA-256 hashes of tokens, compared in constant time.
/// </summary>
public sealed class SetupSessionStore(DbContextOptions<CorfedoDbContext> options, TimeProvider time) : ISetupSessions
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan HandOffLifetime = TimeSpan.FromSeconds(60);

    public async Task<SetupInstallation> GetInstallationAsync(CancellationToken cancellationToken)
    {
        using var suppressed = Suppress();
        await using var db = Open();
        var installation = await db.Installations.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        return new() { Completed = installation?.SetupCompletedAt is not null, WorkspaceId = installation?.DefaultTenantId };
    }

    public async Task<SetupGrant?> StartSetupAsync(CancellationToken cancellationToken)
    {
        using var suppressed = Suppress();
        await using var db = Open();
        var installation = await db.Installations.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (installation is null || installation.SetupCompletedAt is not null) return null;
        var now = time.GetUtcNow();
        return await AddAsync(db, SetupPurpose.Setup, installation.DefaultTenantId ?? Guid.NewGuid(), now + Lifetime, cancellationToken);
    }

    public async Task<SetupGrant?> StartRecoveryAsync(string capability, Guid tenantId, CancellationToken cancellationToken)
    {
        if (Parse(capability) is not var (id, token)) return null;
        using var suppressed = Suppress();
        await using var db = Open();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var now = time.GetUtcNow();
        var row = await db.RecoveryCapabilities.FromSqlInterpolated($"SELECT * FROM system.recovery_capabilities WHERE \"CapabilityId\" = {id} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        if (await db.Installations.AsNoTracking().SingleOrDefaultAsync(cancellationToken) is not { SetupCompletedAt: not null }
            || row is null || row.ConsumedAt is not null || row.ExpiresAt <= now || row.TenantId != tenantId || !Matches(row.TokenHash, token)) return null;
        row.ConsumedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        var grant = await AddAsync(db, SetupPurpose.Recovery, row.TenantId, row.ExpiresAt, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return grant;
    }

    public async Task<SetupCredential?> AuthenticateAsync(string cookieValue, CancellationToken cancellationToken)
    {
        if (Parse(cookieValue) is not var (id, token)) return null;
        using var suppressed = Suppress();
        await using var db = Open();
        var session = await db.SetupSessions.AsNoTracking().SingleOrDefaultAsync(x => x.SessionId == id, cancellationToken);
        return session is not null && Matches(session.TokenHash, token) ? await CurrentAsync(db, session, cancellationToken) : null;
    }

    public async Task<SetupCredential?> GetAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        using var suppressed = Suppress();
        await using var db = Open();
        var session = await db.SetupSessions.AsNoTracking().SingleOrDefaultAsync(x => x.SessionId == sessionId, cancellationToken);
        return session is null ? null : await CurrentAsync(db, session, cancellationToken);
    }

    public async Task<string?> CreateHandOffAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        using var suppressed = Suppress();
        await using var db = Open();
        var session = await db.SetupSessions.SingleOrDefaultAsync(x => x.SessionId == sessionId, cancellationToken);
        if (session is null || await CurrentAsync(db, session, cancellationToken) is not { WorkspaceExists: true }) return null;
        var code = RandomNumberGenerator.GetBytes(32);
        session.HandOffHash = SHA256.HashData(code);
        session.HandOffExpiresAt = time.GetUtcNow() + HandOffLifetime;
        session.Revision = checked(session.Revision + 1);
        await db.SaveChangesAsync(cancellationToken);
        return Format(session.SessionId, code);
    }

    public async Task<SetupGrant?> ConsumeHandOffAsync(string code, Guid tenantId, CancellationToken cancellationToken)
    {
        if (Parse(code) is not var (id, secret)) return null;
        using var suppressed = Suppress();
        await using var db = Open();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var session = await db.SetupSessions.FromSqlInterpolated($"SELECT * FROM system.setup_sessions WHERE \"SessionId\" = {id} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        if (session is not { HandOffHash: { } hash, HandOffExpiresAt: { } expires } || expires <= time.GetUtcNow() || !Matches(hash, secret)
            || await CurrentAsync(db, session, cancellationToken) is not { WorkspaceExists: true } credential || credential.WorkspaceId != tenantId)
            return null;
        var token = RandomNumberGenerator.GetBytes(32);
        session.HandOffHash = null;
        session.HandOffExpiresAt = null;
        session.TokenHash = SHA256.HashData(token);
        session.Revision = checked(session.Revision + 1);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Credential = credential, CookieValue = Format(session.SessionId, token) };
    }

    private async Task<SetupGrant> AddAsync(CorfedoDbContext db, SetupPurpose purpose, Guid workspace, DateTimeOffset expires, CancellationToken cancellationToken)
    {
        var token = RandomNumberGenerator.GetBytes(32);
        var session = new SetupSession
        {
            SessionId = Guid.NewGuid(), Purpose = purpose, WorkspaceId = workspace, TokenHash = SHA256.HashData(token), CreatedAt = time.GetUtcNow(),
            ExpiresAt = expires
        };
        db.SetupSessions.Add(session);
        await db.SaveChangesAsync(cancellationToken);
        return new() { Credential = (await CurrentAsync(db, session, cancellationToken))!, CookieValue = Format(session.SessionId, token) };
    }

    // A setup session acts in the stored setup workspace once one exists and ends with setup completion; a recovery session acts in its workspace
    // of a set-up installation.
    private async Task<SetupCredential?> CurrentAsync(CorfedoDbContext db, SetupSession session, CancellationToken cancellationToken)
    {
        if (session.EndedAt is not null || session.ExpiresAt <= time.GetUtcNow()) return null;
        var installation = await db.Installations.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (installation is null || (installation.SetupCompletedAt is not null) != (session.Purpose == SetupPurpose.Recovery)) return null;
        var workspace = session.Purpose == SetupPurpose.Setup ? installation.DefaultTenantId ?? session.WorkspaceId : session.WorkspaceId;
        var actors = await db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking()
            .Where(x => x.Kind == ActorKind.System && x.State == ActorState.Active).Select(x => x.ActorId).Take(2).ToListAsync(cancellationToken);
        if (actors is not [var system]) return null;
        return new()
        {
            SessionId = session.SessionId, Purpose = (AccessSetupPurpose)session.Purpose, WorkspaceId = workspace, ExpiresAt = session.ExpiresAt, SystemActorId = system,
            WorkspaceExists = await db.AcrossTenants(db.Tenants).AnyAsync(x => x.TenantId == workspace, cancellationToken)
        };
    }

    private static (Guid Id, byte[] Token)? Parse(string value)
    {
        var separator = value.IndexOf('.');
        if (separator != 32 || value.Length > 100 || !Guid.TryParseExact(value[..separator], "N", out var id)) return null;
        try
        {
            var token = Convert.FromBase64String(Pad(value[(separator + 1)..].Replace('-', '+').Replace('_', '/')));
            return token.Length == 32 ? (id, token) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string Pad(string value) => value.PadRight(value.Length + (4 - value.Length % 4) % 4, '=');

    private static string Format(Guid id, byte[] token) =>
        $"{id:N}.{Convert.ToBase64String(token).TrimEnd('=').Replace('+', '-').Replace('/', '_')}";

    private static bool Matches(byte[] hash, byte[] token) => CryptographicOperations.FixedTimeEquals(hash, SHA256.HashData(token));

    private static TransactionScope Suppress() => new(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);

    private CorfedoDbContext Open() => new(options, new() { Kind = DatabaseAccessKind.System });
}
