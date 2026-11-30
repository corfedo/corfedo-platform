using Corfedo.Ai.Runs.Composition;
using Corfedo.Features.Access.Composition;
using Corfedo.Features.Indexing.Composition;
using Corfedo.Features.Integrations.Slack.Composition;
using Corfedo.Features.Integrations.Teams.Composition;
using Corfedo.Features.Search.Composition;
using Corfedo.Features.Sources.Composition;
using Corfedo.Host.Process;
using Corfedo.Identity.Composition;
using Corfedo.Intelligence.Composition;
using Corfedo.Troupe;

namespace Corfedo.Host.Roles;

/// <summary>The Gateway owner and its area components.</summary>
public sealed class GatewayRole : IRole
{
    public static string Name => "gateway";
    public void Compose(IRoleBuilder role) =>
        role.Requires<PlatformProcess>().Requires<GatewayHost>().Requires<GatewaySearch>().Requires<GatewayAccess>().Requires<GatewayIdentity>()
            .Requires<GatewaySlack>().Requires<GatewayTeams>().Requires<GatewayIntelligence>().Requires<RunBoundAuthority>().Requires<GatewaySources>()
            .Requires<GatewayIndexing>();
}
