using Corfedo.Contracts.Access;

namespace Corfedo.Contracts.Identity;

/// <summary>The host-only cookie that carries a setup session's token.</summary>
public static class SetupSessionCookie
{
    public const string Name = "__Host-corfedo-setup";
}

/// <summary>A current setup or recovery session and the workspace it acts in.</summary>
public sealed record SetupCredential
{
    public required Guid SessionId { get; init; }
    public required AccessSetupPurpose Purpose { get; init; }
    /// <summary>The installation's setup workspace once it exists, the session's reserved workspace before; the recovered workspace.</summary>
    public required Guid WorkspaceId { get; init; }
    /// <summary>Whether <see cref="WorkspaceId"/> names an existing workspace.</summary>
    public required bool WorkspaceExists { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    /// <summary>The installation's system actor, which setup operations are invoked as.</summary>
    public required Guid SystemActorId { get; init; }
}

/// <summary>A new or rotated session credential: the cookie value carries the session ID and a random token.</summary>
public sealed record SetupGrant
{
    public required SetupCredential Credential { get; init; }
    public required string CookieValue { get; init; }
}

public sealed record SetupInstallation
{
    public required bool Completed { get; init; }
    public Guid? WorkspaceId { get; init; }
}

/// <summary>
/// Setup and recovery sessions, kept by the Web channel. Only token hashes are stored; codes and capabilities are single-use and are consumed
/// atomically.
/// </summary>
public interface ISetupSessions
{
    Task<SetupInstallation> GetInstallationAsync(CancellationToken cancellationToken);
    /// <summary>Starts a 30-minute setup session; null once setup is complete.</summary>
    Task<SetupGrant?> StartSetupAsync(CancellationToken cancellationToken);
    /// <summary>Consumes a recovery capability of <paramref name="tenantId"/> and starts a recovery session that expires with it; null when it is not valid.</summary>
    Task<SetupGrant?> StartRecoveryAsync(string capability, Guid tenantId, CancellationToken cancellationToken);
    /// <summary>The current session the cookie value names; null when it is unknown, expired, ended or replaced, or setup completed.</summary>
    Task<SetupCredential?> AuthenticateAsync(string cookieValue, CancellationToken cancellationToken);
    /// <summary>The current session by ID, for a sign-in callback whose protected state carries it.</summary>
    Task<SetupCredential?> GetAsync(Guid sessionId, CancellationToken cancellationToken);
    /// <summary>Issues a 60-second single-use code that moves the session to its workspace's host; null when the session is not current.</summary>
    Task<string?> CreateHandOffAsync(Guid sessionId, CancellationToken cancellationToken);
    /// <summary>Consumes a hand-off code on <paramref name="tenantId"/>'s host: rotates the session token and keeps the session's expiry.</summary>
    Task<SetupGrant?> ConsumeHandOffAsync(string code, Guid tenantId, CancellationToken cancellationToken);
}
