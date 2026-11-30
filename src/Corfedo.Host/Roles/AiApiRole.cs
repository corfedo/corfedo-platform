using Corfedo.Ai.Runs.Composition;
using Corfedo.Host.Process;
using Corfedo.Troupe;

namespace Corfedo.Host.Roles;

/// <summary>The AI API owner.</summary>
public sealed class AiApiRole : IRole
{
    public static string Name => "ai-api";
    public void Compose(IRoleBuilder role) => role.Requires<PlatformProcess>().Requires<AiApiHost>().Requires<AiApiOwner>();
}
