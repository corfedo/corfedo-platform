using Corfedo.Runtime.Execution;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Ai.Runs.Composition;

/// <summary>
/// The authority of run-bound tool calls, derived from the stored run, for Gateway and the script role. Processes without it reject run-bound
/// invocations.
/// </summary>
public sealed class RunBoundAuthority : IComponent
{
    public void Compose(IComponentBuilder component) => component.Services(services => services.AddScoped<IRunBoundAuthority, Runs.RunBoundAuthority>());
}
