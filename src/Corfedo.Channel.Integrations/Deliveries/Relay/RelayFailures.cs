namespace Corfedo.Channel.Integrations.Deliveries.Relay;

/// <summary>The delivery's installation is no longer eligible: the run can no longer be read or answered through it.</summary>
public sealed class RelayInstallationInactive : Exception;

/// <summary>The delivery's run can no longer be read as its requester through the installation.</summary>
public sealed class RelayRunUnreadable : Exception;

/// <summary>The delivery's conversation was deleted; its lease holder closes what the provider shows and ends it as withdrawn.</summary>
public sealed class RelayConversationDeleted : Exception;
