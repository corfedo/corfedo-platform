using System.Text.Json.Serialization;

namespace Corfedo.Channel.Web;

// Browser views of installation setup and recovery. Revisions are decimal strings. Secrets, codes and capabilities are accepted, never
// returned; the setup session travels in its own host-only cookie.

[JsonConverter(typeof(JsonStringEnumConverter<BrowserSetupPurpose>))]
public enum BrowserSetupPurpose { Setup, Recovery }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserAppointment>))]
public enum BrowserAppointment { Created, Restored, Reactivated }

/// <summary>
/// Whether the installation is set up, the antiforgery token for setup requests and, with a current setup cookie on this host, the session.
/// <see cref="Base"/> is set on the host where setup starts with the setup secret.
/// </summary>
public sealed record BrowserSetupStatus
{
    public required bool Completed { get; init; }
    public required bool Base { get; init; }
    /// <summary>
    /// What follows a workspace's address in its host name on a multi-tenant installation, such as <c>.corfedo.example</c> with a
    /// non-default port; null on a single-tenant installation, which serves its workspace on its own address.
    /// </summary>
    public string? AddressSuffix { get; init; }
    public required string AntiforgeryToken { get; init; }
    public BrowserSetupSession? Session { get; init; }
}
public sealed record BrowserSetupWorkspace
{
    public required Guid TenantId { get; init; }
    public required string Name { get; init; }
    public required string Slug { get; init; }
    /// <summary>The workspace's address, where its sign-in, callbacks and test sign-ins run.</summary>
    public required string Origin { get; init; }
}
/// <summary>A connection of the setup workspace; the callback URL is the redirect URI to register at the provider.</summary>
public sealed record BrowserSetupConnection
{
    public required BrowserSignInConnectionSummary Connection { get; init; }
    public BrowserSignInRevision? Working { get; init; }
    public BrowserSignInRevision? Candidate { get; init; }
    public required string CallbackUrl { get; init; }
}
/// <summary>The session's own test sign-in: through a candidate, or a recovery verification through the working revision.</summary>
public sealed record BrowserSetupTest
{
    public required bool Verification { get; init; }
    public required Guid ConnectionId { get; init; }
    public required string Revision { get; init; }
    public required string Subject { get; init; }
    public string? Email { get; init; }
    public string? DisplayName { get; init; }
    public required bool Admitted { get; init; }
    public required DateTimeOffset TestedAt { get; init; }
    public required bool ActorDisabled { get; init; }
}
/// <summary>The current setup or recovery session. Test sign-ins start only on the workspace's own host (<see cref="OnWorkspaceHost"/>).</summary>
public sealed record BrowserSetupSession
{
    public required BrowserSetupPurpose Purpose { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public BrowserSetupWorkspace? Workspace { get; init; }
    public required bool OnWorkspaceHost { get; init; }
    public required IReadOnlyList<BrowserSetupConnection> Connections { get; init; }
    public required string AccessRevision { get; init; }
    public BrowserSetupTest? Test { get; init; }
    /// <summary>The workspace's live provisioning directories, which recovery can set from Required to Syncing or detach.</summary>
    public required IReadOnlyList<BrowserSetupDirectory> Directories { get; init; }
    /// <summary>The installation's bundled account service, when the deployment configures one.</summary>
    public BrowserBundledProvider? BundledProvider { get; init; }
}
public sealed record BrowserSetupDirectory
{
    public required Guid DirectoryId { get; init; }
    /// <summary>The sign-in connection the directory is linked to.</summary>
    public required Guid ConnectionId { get; init; }
    public required BrowserScimState State { get; init; }
    public required string Revision { get; init; }
}
/// <summary>Changes a directory at its revision.</summary>
public sealed record BrowserSetupDirectoryChange
{
    public required string ExpectedRevision { get; init; }
}
public sealed record BrowserSetupDirectoryChanged
{
    public required Guid DirectoryId { get; init; }
    public required string Revision { get; init; }
}
/// <summary>The issuer and client ID setup fills for the <see cref="BrowserSignInTemplate.Bundled"/> template; the secret stays on the server.</summary>
public sealed record BrowserBundledProvider
{
    public required string Issuer { get; init; }
    public required string ClientId { get; init; }
}
public sealed record BrowserSetupSecret
{
    public required string Secret { get; init; }
}
public sealed record BrowserSetupRecovery
{
    public required string Capability { get; init; }
}
public sealed record BrowserSetupHandOff
{
    public required string Code { get; init; }
}
/// <summary>The address that continues setup on the workspace's host; it carries a single-use code valid for 60 seconds.</summary>
public sealed record BrowserSetupHandOffCreated
{
    public required string Url { get; init; }
}
public sealed record BrowserSetupWorkspaceCreate
{
    public required string Name { get; init; }
    public required string Slug { get; init; }
}
/// <summary>Confirms the identity of the session's test or verification sign-in through the connection.</summary>
public sealed record BrowserSetupConfirmation
{
    public required Guid ConnectionId { get; init; }
}
public sealed record BrowserSetupCompleted
{
    public required string SignInUrl { get; init; }
}
public sealed record BrowserSetupAppointed
{
    public required BrowserAppointment Appointment { get; init; }
    public required string SignInUrl { get; init; }
}
