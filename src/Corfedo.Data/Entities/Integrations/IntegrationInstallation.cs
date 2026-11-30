namespace Corfedo.Data.Entities.Integrations;

// Values are append-only.
public enum IntegrationProvider { Slack = 1, Teams = 2 }

/// <summary>
/// The lengths of a provider's conversation identifiers that sessions, bindings and deliveries are keyed by. A channel is Slack's channel or Teams'
/// conversation ID; a thread is Slack's thread timestamp and empty for Teams, whose conversation ID already names a channel's thread. A
/// thread of a Teams personal chat is keyed by the chat's ID as its channel and the thread's top-level message as its thread.
/// </summary>
public static class IntegrationConversationIds
{
    public const int MaximumChannelLength = 256, MaximumThreadLength = 64;
}

public enum IntegrationInstallationState { Active = 0, Suspended = 1, ReauthorizationRequired = 2, Uninstalled = 3 }

public enum IntegrationSelectionMode { All = 0, Only = 1 }

public enum IntegrationChannelMode { Off = 0, Selected = 1, All = 2 }

/// <summary>A selected external channel: its ID, which requests match, and its name when the selection was last saved.</summary>
public sealed class InstallationChannel
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
}

/// <summary>The repositories every run started through an installation may read.</summary>
public sealed class IntegrationResourceSelection
{
    public IntegrationSelectionMode Mode { get; set; }
    public long[] RepositoryIds { get; set; } = [];
}

/// <summary>
/// One provider app installed into one external workspace, bound to one tenant. The app is the provider app record the installation was
/// installed through; (app, external workspace) is unique among installations that are not uninstalled, and an install never moves a
/// workspace to another tenant. Uninstalled is final: a later install creates a new installation. The access revision advances when the resource selection narrows, which starts new conversations for later requests.
/// </summary>
public sealed class IntegrationInstallation
{
    public Guid InstallationId { get; set; }
    public Guid TenantId { get; set; }
    public IntegrationProvider Provider { get; set; }
    public Guid AppId { get; set; }
    // The provider's workspace identity, for Slack the team ID and for Teams the Entra tenant ID, and its display name when installed.
    public string ExternalWorkspaceId { get; set; } = "";
    public string ExternalWorkspaceName { get; set; } = "";
    public string BotUserId { get; set; } = "";
    // The bot token in a tenant secret envelope; write-only, removed on uninstall.
    public Guid? CredentialSecretId { get; set; }
    public string[] Scopes { get; set; } = [];
    public Guid? ProfileId { get; set; }
    public IntegrationResourceSelection Selection { get; set; } = new();
    // Mentions are answered in no channel, in the selected channels or in every channel the app is in; the selection is kept across modes.
    public List<InstallationChannel> Channels { get; set; } = [];
    public IntegrationChannelMode ChannelMode { get; set; }
    public IntegrationInstallationState State { get; set; }
    public long AccessRevision { get; set; } = 1;
    public Guid InstalledByActorId { get; set; }
    public DateTimeOffset InstalledAt { get; set; }
    public DateTimeOffset? UninstalledAt { get; set; }
    public long Revision { get; set; } = 1;
}
