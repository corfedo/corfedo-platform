using System.Text;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Access;

/// <summary>A setup session's purpose: setting up the installation, or recovering one workspace.</summary>
public enum AccessSetupPurpose { Setup = 0, Recovery = 1 }

/// <summary>How a recovery appointment changed the appointed actor's membership.</summary>
public enum AccessAppointment { Created = 0, Restored = 1, Reactivated = 2 }

// Setup operations are invoked by the Web channel as the installation's system actor with the setup session as the credential reference.
// They run in a system scope bound to the session's workspace. Each handler checks the session itself; setup authority never satisfies a
// workspace permission.

[MessagePackObject]
public sealed record SetupWorkspace
{
    [Key(0)] public required Guid TenantId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public required string Slug { get; init; }
}

[MessagePackObject]
public sealed record SetupConnection
{
    [Key(0)] public required SignInConnectionSummary Connection { get; init; }
    [Key(1)] public SignInConfiguration? Working { get; init; }
    [Key(2)] public SignInConfiguration? Candidate { get; init; }
}

/// <summary>The setup session's own test sign-in: through a candidate, or through the working revision (recovery verification).</summary>
[MessagePackObject]
public sealed record SetupTest
{
    [Key(0)] public required bool Verification { get; init; }
    [Key(1)] public required Guid ConnectionId { get; init; }
    [Key(2)] public required long Revision { get; init; }
    [Key(3)] public required string Subject { get; init; }
    [Key(4)] public string? Email { get; init; }
    [Key(5)] public string? DisplayName { get; init; }
    /// <summary>Whether the token satisfied the tested revision's admission conditions.</summary>
    [Key(6)] public required bool Admitted { get; init; }
    [Key(7)] public required DateTimeOffset TestedAt { get; init; }
    /// <summary>The identity belongs to a disabled account, which setup and recovery cannot make an administrator.</summary>
    [Key(8)] public required bool ActorDisabled { get; init; }
}

/// <summary>The setup session, its workspace once it exists, the workspace's connections and the session's test.</summary>
[Operation("access.setup.status", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresActor]
[SetupSystemScope]
[MessagePackObject]
public sealed record GetSetupStatusRequest : IOperation<GetSetupStatusResponse>;

[MessagePackObject]
public sealed record GetSetupStatusResponse
{
    [Key(0)] public required AccessSetupPurpose Purpose { get; init; }
    [Key(1)] public required DateTimeOffset ExpiresAt { get; init; }
    [Key(2)] public SetupWorkspace? Workspace { get; init; }
    [Key(3)] public required IReadOnlyList<SetupConnection> Connections { get; init; }
    /// <summary>The workspace's access revision, which guards its allowed set; zero before the workspace exists.</summary>
    [Key(4)] public required long AccessRevision { get; init; }
    [Key(5)] public SetupTest? Test { get; init; }
    /// <summary>The workspace's live provisioning directories, which recovery can set from Required to Syncing or detach.</summary>
    [Key(6)] public required IReadOnlyList<SetupDirectory> Directories { get; init; }
}

[MessagePackObject]
public sealed record SetupDirectory
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    [Key(1)] public required Guid ConnectionId { get; init; }
    [Key(2)] public required AccessScimState State { get; init; }
    [Key(3)] public required long Revision { get; init; }
}

/// <summary>
/// Creates the installation's one setup workspace and stores the hosting mode with it. Refused once a workspace exists; every setup session
/// continues in the stored workspace.
/// </summary>
[Operation("access.setup.workspace.create", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresActor]
[SetupSystemScope]
[MessagePackObject]
public sealed record CreateSetupWorkspaceRequest : IOperation<CreateSetupWorkspaceResponse>
{
    public const int MaximumNameLength = 200;
    [Key(0)] public required string Name { get; init; }
    [Key(1)] public required string Slug { get; init; }
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > MaximumNameLength || Name != Name.Trim() || Name.Any(char.IsControl))
            throw new OperationFailure(FailureCode.InvalidArgument, $"A workspace name has 1–{MaximumNameLength} characters without surrounding spaces or control characters.");
        TenantSlugs.Validate(Slug);
    }
}

[MessagePackObject]
public sealed record CreateSetupWorkspaceResponse
{
    [Key(0)] public required SetupWorkspace Workspace { get; init; }
}

/// <summary>Creates a draft connection in the setup workspace under the rules of Settings › Sign-in.</summary>
[Operation("access.setup.connection.create", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresActor]
[SetupSystemScope]
[MessagePackObject]
public sealed record CreateSetupConnectionRequest : IOperation<CreateSetupConnectionResponse>
{
    [Key(0)] public required string Name { get; init; }
    [Key(1)] public required SignInConfigurationInput Configuration { get; init; }
    [Key(2)] public required string ClientSecret { get; init; }
    public void Validate()
    {
        SignInRules.Name(Name);
        SignInRules.Configuration(Configuration);
        SignInRules.Secret(ClientSecret);
    }
}

/// <summary>Renames a connection and writes a new candidate configuration under the rules of Settings › Sign-in.</summary>
[Operation("access.setup.connection.change", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresActor]
[SetupSystemScope]
[MessagePackObject]
public sealed record ChangeSetupConnectionRequest : IOperation<ChangeSetupConnectionResponse>
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    [Key(2)] public required string Name { get; init; }
    [Key(3)] public required SignInConfigurationInput Configuration { get; init; }
    [Key(4)] public string? ClientSecret { get; init; }
    public void Validate()
    {
        SignInRules.Connection(ConnectionId);
        SignInRules.Revision(ExpectedRevision);
        SignInRules.Name(Name);
        SignInRules.Configuration(Configuration);
        if (ClientSecret is not null) SignInRules.Secret(ClientSecret);
    }
}

/// <summary>Replaces a connection's client secret under the rules of Settings › Sign-in.</summary>
[Operation("access.setup.secret.rotate", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresActor]
[SetupSystemScope]
[MessagePackObject]
public sealed record RotateSetupSecretRequest : IOperation<RotateSetupSecretResponse>
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    [Key(2)] public required string ClientSecret { get; init; }
    public void Validate()
    {
        SignInRules.Connection(ConnectionId);
        SignInRules.Revision(ExpectedRevision);
        SignInRules.Secret(ClientSecret);
    }
}

/// <summary>Authorizes the setup session's test sign-in through a connection's candidate; returns the candidate revision.</summary>
[Operation("access.setup.test.start", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresActor]
[SetupSystemScope]
[MessagePackObject]
public sealed record StartSetupTestRequest : IOperation<StartSetupTestResponse>
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    public void Validate() => SignInRules.Connection(ConnectionId);
}

/// <summary>
/// Authorizes the recovery session's verification sign-in through the working revision of an enabled connection of the allowed set, also a
/// deployment-managed one, whether or not a candidate is pending; returns the working revision.
/// </summary>
[Operation("access.setup.verify.start", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresActor]
[SetupSystemScope]
[MessagePackObject]
public sealed record StartSetupVerificationRequest : IOperation<StartSetupVerificationResponse>
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    public void Validate() => SignInRules.Connection(ConnectionId);
}

[MessagePackObject]
public sealed record StartSetupVerificationResponse
{
    [Key(0)] public required long WorkingRevision { get; init; }
}

/// <summary>
/// Records the verified outcome of the setup session's test or verification sign-in on that session. The issuer invokes it on the Issuer
/// channel when the sign-in completes; it creates no session or membership. A candidate test is also the connection's last test.
/// </summary>
[Operation("access.setup.test.record", PlatformRole.Gateway)]
[Expose(PlatformRole.Issuer)]
[RequiresActor]
[SetupSystemScope]
[MessagePackObject]
public sealed record RecordSetupTestRequest : IOperation<RecordSetupTestResponse>
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required bool Verification { get; init; }
    [Key(3)] public required string Subject { get; init; }
    [Key(4)] public string? Email { get; init; }
    [Key(5)] public string? DisplayName { get; init; }
    [Key(6)] public required bool Admitted { get; init; }
    public void Validate()
    {
        SignInRules.Connection(ConnectionId);
        SignInRules.Revision(Revision);
        if (string.IsNullOrEmpty(Subject) || Encoding.UTF8.GetByteCount(Subject) > 512 || Email?.Length > 320 || DisplayName?.Length > 200)
            throw new OperationFailure(FailureCode.InvalidArgument, "A test sign-in records a bounded subject and profile.");
    }
}

[MessagePackObject]
public sealed record RecordSetupTestResponse
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long Revision { get; init; }
}

/// <summary>Recovery: activates a tested candidate or re-enables a connection, without the lockout refusal of Settings › Sign-in.</summary>
[Operation("access.setup.activate", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresActor]
[SetupSystemScope]
[MessagePackObject]
public sealed record ActivateSetupConnectionRequest : IOperation<ActivateSetupConnectionResponse>
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    public void Validate()
    {
        SignInRules.Connection(ConnectionId);
        SignInRules.Revision(ExpectedRevision);
    }
}

/// <summary>Recovery: disables an enabled connection, without the lockout refusal of Settings › Sign-in.</summary>
[Operation("access.setup.disable", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresActor]
[SetupSystemScope]
[MessagePackObject]
public sealed record DisableSetupConnectionRequest : IOperation<DisableSetupConnectionResponse>
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    public void Validate()
    {
        SignInRules.Connection(ConnectionId);
        SignInRules.Revision(ExpectedRevision);
    }
}

/// <summary>Recovery: sets the allowed connections and the preferred one, without the lockout refusal of Settings › Sign-in.</summary>
[Operation("access.setup.allowed.set", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresActor]
[SetupSystemScope]
[MessagePackObject]
public sealed record SetSetupAllowedConnectionsRequest : IOperation<SetSetupAllowedConnectionsResponse>
{
    [Key(0)] public required IReadOnlyList<Guid> Allowed { get; init; }
    [Key(1)] public Guid? Preferred { get; init; }
    [Key(2)] public required long ExpectedAccessRevision { get; init; }
    public void Validate() => new SetAllowedSignInConnectionsRequest { Allowed = Allowed, Preferred = Preferred, ExpectedAccessRevision = ExpectedAccessRevision }.Validate();
}

/// <summary>
/// Completes setup with the session's test of the connection's current candidate, which satisfied its admission conditions: the tested
/// identity becomes the workspace's administrator, the connection becomes enabled, allowed and preferred, and setup authority ends.
/// </summary>
[Operation("access.setup.complete", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresActor]
[SetupSystemScope]
[MessagePackObject]
public sealed record CompleteSetupRequest : IOperation<CompleteSetupResponse>
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    public void Validate() => SignInRules.Connection(ConnectionId);
}

[MessagePackObject]
public sealed record CompleteSetupResponse
{
    [Key(0)] public required SetupWorkspace Workspace { get; init; }
    [Key(1)] public required Guid ActorId { get; init; }
}

/// <summary>
/// Recovery: makes the identity of the session's verification sign-in an active administrator of the workspace, restoring a removed or
/// suspended membership or creating one, and ends recovery. A disabled account is refused; no revoked credential returns.
/// </summary>
[Operation("access.setup.appoint", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresActor]
[SetupSystemScope]
[MessagePackObject]
public sealed record AppointAdministratorRequest : IOperation<AppointAdministratorResponse>
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    public void Validate() => SignInRules.Connection(ConnectionId);
}

[MessagePackObject]
public sealed record AppointAdministratorResponse
{
    [Key(0)] public required Guid ActorId { get; init; }
    [Key(1)] public required AccessAppointment Appointment { get; init; }
}

/// <summary>
/// Recovery: sets a directory from Required to Syncing at its expected revision, so the members it kept out sign in again, as an administrator's
/// change does.
/// </summary>
[Operation("access.setup.directory.sync", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresActor]
[SetupSystemScope]
[MessagePackObject]
public sealed record SyncRecoveryDirectoryRequest : IOperation<SyncRecoveryDirectoryResponse>
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    public void Validate()
    {
        ProvisioningRules.Directory(DirectoryId);
        SignInRules.Revision(ExpectedRevision);
    }
}

/// <summary>
/// Recovery: detaches a directory at its expected revision, as an administrator's detachment does, without the administrator safeguard: the
/// appointment that follows restores an administrator.
/// </summary>
[Operation("access.setup.directory.detach", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresActor]
[SetupSystemScope]
[MessagePackObject]
public sealed record DetachRecoveryDirectoryRequest : IOperation<DetachRecoveryDirectoryResponse>
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    [Key(1)] public required long ExpectedRevision { get; init; }
    public void Validate()
    {
        ProvisioningRules.Directory(DirectoryId);
        SignInRules.Revision(ExpectedRevision);
    }
}

[MessagePackObject]
public sealed record SyncRecoveryDirectoryResponse
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    [Key(1)] public required long Revision { get; init; }
}

[MessagePackObject]
public sealed record DetachRecoveryDirectoryResponse
{
    [Key(0)] public required Guid DirectoryId { get; init; }
    [Key(1)] public required long Revision { get; init; }
}

/// <summary>Recovery: ends the recovery session without an appointment.</summary>
[Operation("access.setup.end", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresActor]
[SetupSystemScope]
[MessagePackObject]
public sealed record EndRecoveryRequest : IOperation<EndRecoveryResponse>;

[MessagePackObject]
public sealed record EndRecoveryResponse
{
    [Key(0)] public required DateTimeOffset EndedAt { get; init; }
}

[MessagePackObject]
public sealed record StartSetupTestResponse
{
    [Key(0)] public required long CandidateRevision { get; init; }
}

[MessagePackObject]
public sealed record SetSetupAllowedConnectionsResponse
{
    [Key(0)] public required long AccessRevision { get; init; }
}

[MessagePackObject]
public sealed record CreateSetupConnectionResponse
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required AccessSignInState State { get; init; }
}

[MessagePackObject]
public sealed record ChangeSetupConnectionResponse
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required AccessSignInState State { get; init; }
}

[MessagePackObject]
public sealed record RotateSetupSecretResponse
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required AccessSignInState State { get; init; }
}

[MessagePackObject]
public sealed record ActivateSetupConnectionResponse
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required AccessSignInState State { get; init; }
}

[MessagePackObject]
public sealed record DisableSetupConnectionResponse
{
    [Key(0)] public required Guid ConnectionId { get; init; }
    [Key(1)] public required long Revision { get; init; }
    [Key(2)] public required AccessSignInState State { get; init; }
}
