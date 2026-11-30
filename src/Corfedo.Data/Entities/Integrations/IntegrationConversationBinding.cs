namespace Corfedo.Data.Entities.Integrations;

/// <summary>
/// The conversation that one linked actor's requests in one external thread of an installation continue. It records the installation's access
/// revision when bound; after the revision advances, the thread's next request starts a new conversation and rebinds.
/// </summary>
public sealed class IntegrationConversationBinding
{
    public Guid TenantId { get; set; }
    public Guid InstallationId { get; set; }
    public string ExternalChannelId { get; set; } = "";
    public string ExternalThreadId { get; set; } = "";
    public Guid ActorId { get; set; }
    public Guid ConversationId { get; set; }
    public long AccessRevision { get; set; }
    public DateTimeOffset BoundAt { get; set; }
}
