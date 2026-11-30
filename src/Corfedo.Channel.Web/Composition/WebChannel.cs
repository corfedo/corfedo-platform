using Corfedo.Contracts.Hosting;
using Corfedo.Troupe;
using Corfedo.Troupe.AspNetCore;

namespace Corfedo.Channel.Web.Composition;

/// <summary>
/// The Web channel: the Web API, labelled for Browser admission, with its browser transport protections, and the client's assets with the
/// client fallback. The Assets stage rejects plain HTTP before the assets and the fallback run. The setup endpoints read the registered
/// <c>AccessSetupOptions</c> of the process's Access setup settings.
/// </summary>
public sealed class WebChannel : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Services(services => services.AddWebApi());
        component.Use(Stages.WebApi, application => application.UseWebApi());
        component.Use(Stages.Assets, WebAssets.UseHttpsGuard);
        component.Endpoints(endpoints =>
        {
            endpoints.MapWebApi();
            WebAssets.MapWebAssets(endpoints);
        });
    }
}
