using Corfedo.Contracts.Hosting;
using Corfedo.Troupe;
using Corfedo.Troupe.AspNetCore;
using Microsoft.AspNetCore.Builder;

namespace Corfedo.Runtime.Hosting.Composition;

/// <summary>Explicit root routing, before every endpoint-aware middleware.</summary>
public sealed class Routing : IComponent
{
    public void Compose(IComponentBuilder component) => component.Use(Stages.Routing, application => application.UseRouting());
}
