namespace Corfedo.Data.Entities.System;

public enum SetupPurpose { Setup = 0, Recovery = 1 }

/// <summary>Which revision a setup session's test sign-in went through: the candidate, or the working revision (recovery verification).</summary>
public enum SetupTestKind { Candidate = 0, Verification = 1 }

/// <summary>
/// A browser's setup or recovery authority. The cookie carries the session ID and a random token; only the token's hash is stored. A
/// <see cref="SetupPurpose.Setup"/> session reserves <see cref="WorkspaceId"/> before the setup workspace exists and continues in the
/// installation's stored workspace once it does. The test fields hold the session's own test sign-in evidence.
/// </summary>
public sealed class SetupSession
{
    public Guid SessionId { get; set; }
    public SetupPurpose Purpose { get; set; }
    public Guid WorkspaceId { get; set; }
    public byte[] TokenHash { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public byte[]? HandOffHash { get; set; }
    public DateTimeOffset? HandOffExpiresAt { get; set; }
    public SetupTestKind? TestKind { get; set; }
    public Guid? TestConnectionId { get; set; }
    public long? TestRevision { get; set; }
    public string? TestSubject { get; set; }
    public string? TestEmail { get; set; }
    public string? TestDisplayName { get; set; }
    public bool? TestAdmitted { get; set; }
    public DateTimeOffset? TestedAt { get; set; }
    public long Revision { get; set; } = 1;
}

/// <summary>A single-use recovery capability for one workspace, issued with deployment credentials; only the token's hash is stored.</summary>
public sealed class RecoveryCapability
{
    public Guid CapabilityId { get; set; }
    public Guid TenantId { get; set; }
    public byte[] TokenHash { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
}
