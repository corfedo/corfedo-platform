using Corfedo.Channel.Api.Composition;
using Corfedo.Host.Process;
using Corfedo.Host.Transport;
using Corfedo.Identity.Composition;
using Corfedo.Troupe;

namespace Corfedo.Host.Roles;

/// <summary>The public API: the Api channel and its bearer token validation.</summary>
public sealed class ApiRole : IRole
{
    public static string Name => "api";
    public void Compose(IRoleBuilder role) =>
        role.Requires<PlatformProcess>().Requires<PublicApiChannel>().Requires<ApiTokenValidation>().Requires<ApiCalls>();
}
