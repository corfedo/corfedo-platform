using Corfedo.Host.Process;
using Corfedo.Host.Transport;
using Corfedo.Identity.Composition;
using Corfedo.Troupe;

namespace Corfedo.Host.Roles;

/// <summary>The issuer: OAuth issuance, sign-in completion and the browser HTTPS listener.</summary>
public sealed class IssuerRole : IRole
{
    public static string Name => "issuer";
    public void Compose(IRoleBuilder role) =>
        role.Requires<PlatformProcess>().Requires<OAuthIssuer>().Requires<SignInCompletion>().Requires<IssuerCalls>().Requires<BrowserHttps>();
}
