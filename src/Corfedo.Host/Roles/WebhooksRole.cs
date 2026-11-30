using Corfedo.Features.Integrations.Slack.Composition;
using Corfedo.Features.Integrations.Teams.Composition;
using Corfedo.Host.Process;
using Corfedo.Troupe;

namespace Corfedo.Host.Roles;

/// <summary>The webhooks role: the Slack request URLs, the Teams messaging endpoints and forwarded consent, and the operations it owns, which record their requests.</summary>
public sealed class WebhooksRole : IRole
{
    public static string Name => "webhooks";
    public void Compose(IRoleBuilder role) => role.Requires<PlatformProcess>().Requires<WebhooksSlack>().Requires<WebhooksTeams>().Requires<WebhooksHost>();
}
