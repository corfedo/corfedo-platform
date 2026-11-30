using Corfedo.Ai.Execution.Composition;
using Corfedo.Host.Process;
using Corfedo.Host.Transport;
using Corfedo.Troupe;

namespace Corfedo.Host.Roles;

/// <summary>The AI Executor owner and its destinations.</summary>
public sealed class AiExecutorRole : IRole
{
    public static string Name => "ai-executor";
    public void Compose(IRoleBuilder role) =>
        role.Requires<PlatformProcess>().Requires<AiExecutorHost>().Requires<AiExecutorOwner>().Requires<AiInstanceDispatch>()
            .Requires<AiExecutorCalls>();
}
