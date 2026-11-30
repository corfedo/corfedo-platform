using Corfedo.Channel.Web.Composition;
using Corfedo.Features.Access.Composition;
using Corfedo.Features.Integrations.Slack.Composition;
using Corfedo.Features.Integrations.Teams.Composition;
using Corfedo.Host.Process;
using Corfedo.Host.Transport;
using Corfedo.Identity.Composition;
using Corfedo.Troupe;

namespace Corfedo.Host.Roles;

/// <summary>Web: the Web channel with its setup settings, the Slack and Teams callbacks of the finder host, browser sign-in and admission, and the browser HTTPS listener.</summary>
public sealed class WebRole : IRole
{
    public static string Name => "web";
    public void Compose(IRoleBuilder role) =>
        role.Requires<PlatformProcess>().Requires<WebChannel>().Requires<AccessSetup>().Requires<SlackCallback>().Requires<TeamsCallback>().Requires<BrowserSignIn>()
            .Requires<BrowserAdmission>().Requires<WebCalls>().Requires<BrowserHttps>();
}
