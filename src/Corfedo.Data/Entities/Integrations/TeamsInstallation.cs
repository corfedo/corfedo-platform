namespace Corfedo.Data.Entities.Integrations;

/// <summary>
/// The Teams settings of an <see cref="IntegrationInstallation"/>, 1:1 by installation ID. The row exists once a setting was changed; an
/// installation without one has every setting at its default. With <see cref="PersonalChatThreads"/>, on by default, each top-level message
/// of a personal chat is its own conversation, answered in the thread under it. Without it a personal chat is one conversation, answered at
/// its top level, for a tenant where Teams refuses posts to a personal chat's threads.
/// </summary>
public sealed class TeamsInstallation
{
    public Guid InstallationId { get; set; }
    public Guid TenantId { get; set; }
    public bool PersonalChatThreads { get; set; }
}
