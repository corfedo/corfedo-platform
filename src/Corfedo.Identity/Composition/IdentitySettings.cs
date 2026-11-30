using Corfedo.Identity.ApiKeys;
using Corfedo.Runtime.Configuration;
using Corfedo.Troupe;

namespace Corfedo.Identity.Composition;

/// <summary>The installation's API key limits (<c>Identity:ApiKeys</c>), read by the Gateway, the issuer and token validation.</summary>
public sealed class IdentitySettings : IComponent
{
    public void Compose(IComponentBuilder component) => component.Settings<ApiKeyLimits>();
}
