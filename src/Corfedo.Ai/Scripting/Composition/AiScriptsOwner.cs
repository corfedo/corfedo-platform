using Corfedo.Ai.Scripting.Engine;
using Corfedo.Ai.Scripting.Limits;
using Corfedo.Runtime.Configuration;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Ai.Scripting.Composition;

/// <summary>
/// The script role's collaborators (<c>Ai:Scripting</c>): the engine host, this process's script slots and its live memory guard, and the run-bound authority of a script call. Scripts call
/// Gateway through the host's gateway of the script workload.
/// </summary>
public sealed class AiScriptsOwner : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<OperationInvocation>();
        component.Settings<ScriptingOptions>();
        component.Services(services => services.AddSingleton<LiveMemoryGuard>().AddSingleton<ScriptSlots>().AddSingleton<ScriptEngine>()
            .AddScoped<ScriptAuthority>());
    }
}
