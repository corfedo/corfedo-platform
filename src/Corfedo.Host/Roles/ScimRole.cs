using Corfedo.Features.Access.Scim.Composition;
using Corfedo.Host.Process;
using Corfedo.Troupe;

namespace Corfedo.Host.Roles;

/// <summary>The scim role: the SCIM endpoint of workspace directories and the operations it owns.</summary>
public sealed class ScimRole : IRole
{
    public static string Name => "scim";
    public void Compose(IRoleBuilder role) => role.Requires<PlatformProcess>().Requires<ScimProvisioning>().Requires<ScimHost>();
}
