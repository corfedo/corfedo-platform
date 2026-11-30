using Corfedo.Troupe;

namespace Corfedo.Channel.Api.Composition;

/// <summary>
/// The OpenAPI document <c>api-v1</c> of the public API, described for the reserved example workspace <see cref="Origin"/> so that the
/// description does not depend on a deployment.
/// </summary>
public sealed class PublicApiDescription : IComponent
{
    public static readonly Uri Origin = new("https://workspace.corfedo.example/");

    public void Compose(IComponentBuilder component)
    {
        component.Requires<PublicApiChannel>();
        component.Services(services => services.AddPublicApi(Origin));
    }
}
