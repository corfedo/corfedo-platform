using Corfedo.Identity.SignIn;
using Corfedo.Runtime.Configuration;
using Corfedo.Troupe;

namespace Corfedo.Identity.Composition;

/// <summary>The upstream sign-in egress policy (<c>Identity:IssuerEgress</c>), shared by sign-in and sign-in administration.</summary>
public sealed class IssuerEgressSettings : IComponent
{
    public void Compose(IComponentBuilder component) => component.Settings<IssuerEgress>();
}
