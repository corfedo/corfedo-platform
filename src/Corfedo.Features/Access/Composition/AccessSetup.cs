using Corfedo.Contracts.Access;
using Corfedo.Runtime.Configuration;
using Corfedo.Troupe;

namespace Corfedo.Features.Access.Composition;

/// <summary>The installation's setup settings (<c>Access:Setup</c>), which Web's setup endpoints read.</summary>
public sealed class AccessSetup : IComponent
{
    public void Compose(IComponentBuilder component) => component.Settings<AccessSetupOptions>();
}
