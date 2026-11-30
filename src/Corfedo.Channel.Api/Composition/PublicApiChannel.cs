using Corfedo.Contracts.Hosting;
using Corfedo.Troupe;
using Corfedo.Troupe.AspNetCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Api.Composition;

/// <summary>
/// The public API on the Api channel: its ingress failure format and error stage, the HTTPS requirement, authentication discovery and the
/// routes labelled for Api admission.
/// </summary>
public sealed class PublicApiChannel : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Services(services => services.AddSingleton(new IngressFailureFormat { PathPrefix = "/api/v1", Rejection = ApiErrors.Rejection }));
        component.Use(Stages.ApiErrors, application => application.UsePublicApi());
        component.Use(Stages.OAuth, application => application.RequirePublicApiHttps());
        component.Endpoints(endpoints =>
        {
            endpoints.MapAuthenticationDiscovery();
            endpoints.MapPublicApi();
        });
    }
}
