using Corfedo.Ai.Runs.Composition;
using Corfedo.Ai.Scripting.Composition;
using Corfedo.Host.Process;
using Corfedo.Host.Transport;
using Corfedo.Troupe;

namespace Corfedo.Host.Roles;

/// <summary>The script role: the owner of agent scripts, its destinations and the run-bound authority of the scripts' incoming calls.</summary>
public sealed class AiScriptsRole : IRole
{
    public static string Name => "ai-scripts";
    public void Compose(IRoleBuilder role) =>
        role.Requires<PlatformProcess>().Requires<AiScriptsHost>().Requires<AiScriptsOwner>().Requires<RunBoundAuthority>().Requires<AiScriptsCalls>();
}
