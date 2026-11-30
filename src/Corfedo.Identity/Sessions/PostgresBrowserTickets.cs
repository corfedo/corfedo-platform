using Corfedo.Contracts.Identity;
using System.Security.Cryptography;
using System.Text;
using System.Transactions;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Snapshots;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.Sessions;

/// <summary>
/// Server-side tickets are disposable session material. Retrieval admits a ticket from the ticket and session snapshots, which follow
/// PostgreSQL through the change feed, and unprotects a new ticket for every request; writes read and change PostgreSQL directly.
/// </summary>
public sealed class PostgresBrowserTickets(DbContextOptions<CorfedoDbContext> options, IDataProtectionProvider protection, TimeProvider time,
    SnapshotStore<string, StoredBrowserTicket> tickets, SnapshotStore<Guid, StoredBrowserSession> sessions) : ITicketStore
{
    private readonly IDataProtector _protector = protection.CreateProtector("Corfedo.BrowserTicket.v1");
    public Task<string> StoreAsync(AuthenticationTicket ticket) => StoreAsync(ticket, CancellationToken.None);
    public Task RenewAsync(string key, AuthenticationTicket ticket) => RenewAsync(key, ticket, CancellationToken.None);
    public Task<AuthenticationTicket?> RetrieveAsync(string key) => RetrieveAsync(key, CancellationToken.None);
    public Task RemoveAsync(string key) => RemoveAsync(key, CancellationToken.None);

    public async Task<string> StoreAsync(AuthenticationTicket ticket, CancellationToken cancellationToken)
    {
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        using var suppressed = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        await using var db = Open();
        var session = await RequireSessionAsync(db, ticket, cancellationToken);
        var serialized = Protect(ticket);
        db.BrowserTickets.Add(new() { TicketHash = Hash(key)!, SessionId = session.SessionId,
            ExpiresAt = ticket.Properties.ExpiresUtc!.Value, ProtectedTicket = serialized });
        await db.SaveChangesAsync(cancellationToken);
        return key;
    }

    public async Task RenewAsync(string key, AuthenticationTicket ticket, CancellationToken cancellationToken)
    {
        var hash = Hash(key);
        if (hash is null) return;
        using var suppressed = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        await using var db = Open();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var row = await Locked(db, hash).SingleOrDefaultAsync(cancellationToken);
        if (row is null || row.ExpiresAt <= time.GetUtcNow()) return;
        var session = await RequireSessionAsync(db, ticket, cancellationToken);
        if (row.SessionId != session.SessionId) throw new InvalidOperationException("Browser ticket ownership cannot change.");
        row.ExpiresAt = ticket.Properties.ExpiresUtc!.Value;
        row.ProtectedTicket = Protect(ticket);
        // Held tickets depend on their session's announcements; renewal and removal leave the session revision unchanged.
        ChangeFeed.Record(db, ChangeKind.SessionSecurity, null, session.SessionId, session.Revision);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<AuthenticationTicket?> RetrieveAsync(string key, CancellationToken cancellationToken)
    {
        var hash = Hash(key);
        if (hash is null) return null;
        var stored = await tickets.GetAsync(hash, cancellationToken);
        var now = time.GetUtcNow();
        if (stored is null || stored.ExpiresAt <= now) return null;
        var session = await sessions.GetAsync(stored.SessionId, cancellationToken);
        if (session is null || !SessionAdmission.Current(session, now)) return null;
        byte[] plaintext;
        try
        {
            plaintext = _protector.Unprotect(stored.ProtectedTicket);
        }
        catch (CryptographicException)
        {
            return null;
        }
        try
        {
            var ticket = TicketSerializer.Default.Deserialize(plaintext);
            if (ticket is null || ticket.AuthenticationScheme != AuthenticationIdentity.BrowserScheme || ticket.Properties.ExpiresUtc != stored.ExpiresAt
                || AuthenticationIdentity.Identifier(ticket.Principal, AuthenticationIdentity.SessionClaim) != session.SessionId
                || AuthenticationIdentity.Identifier(ticket.Principal, AuthenticationIdentity.ActorClaim) != session.ActorId
                || AuthenticationIdentity.Identifier(ticket.Principal, AuthenticationIdentity.ConnectionClaim) != session.ConnectionId) return null;
            return ticket;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public async Task RemoveAsync(string key, CancellationToken cancellationToken)
    {
        var hash = Hash(key);
        if (hash is null) return;
        using var suppressed = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        await using var db = Open();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var row = await Locked(db, hash).SingleOrDefaultAsync(cancellationToken);
        if (row is null) return;
        db.BrowserTickets.Remove(row);
        var revision = await db.AuthenticationSessions.Where(x => x.SessionId == row.SessionId).Select(x => x.Revision).SingleAsync(cancellationToken);
        ChangeFeed.Record(db, ChangeKind.SessionSecurity, null, row.SessionId, revision);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task<StoredBrowserSession> RequireSessionAsync(CorfedoDbContext db, AuthenticationTicket ticket, CancellationToken cancellationToken)
    {
        if (ticket.AuthenticationScheme != AuthenticationIdentity.BrowserScheme || ticket.Principal.Identity?.IsAuthenticated != true)
            throw new InvalidOperationException("Only bound browser authentication tickets may be stored.");
        var reference = new SessionReference
        {
            SessionId = AuthenticationIdentity.Identifier(ticket.Principal, AuthenticationIdentity.SessionClaim),
            ActorId = AuthenticationIdentity.Identifier(ticket.Principal, AuthenticationIdentity.ActorClaim),
            ConnectionId = AuthenticationIdentity.Identifier(ticket.Principal, AuthenticationIdentity.ConnectionClaim)
        };
        var now = time.GetUtcNow();
        var session = await SessionAdmission.ReadSession(db, reference.SessionId, cancellationToken);
        if (!SessionAdmission.Current(session, reference, now) || ticket.Properties.ExpiresUtc is not { } expires || expires <= now || expires > session.ExpiresAt)
            throw new InvalidOperationException("Browser ticket requires a current session and bounded expiration.");
        return session;
    }

    private static IQueryable<BrowserTicket> Locked(CorfedoDbContext db, string hash) =>
        db.BrowserTickets.FromSqlInterpolated($"SELECT * FROM system.browser_tickets WHERE \"TicketHash\" = {hash} FOR UPDATE");

    private byte[] Protect(AuthenticationTicket ticket)
    {
        var plaintext = TicketSerializer.Default.Serialize(ticket);
        try
        {
            if (plaintext.Length > 60000) throw new InvalidOperationException("Browser ticket exceeds its storage bound.");
            return _protector.Protect(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static string? Hash(string key) => key.Length == 64 && key.All(char.IsAsciiHexDigit)
        ? Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(key))) : null;

    private CorfedoDbContext Open() => new(options, new() { Kind = DatabaseAccessKind.System });
}
