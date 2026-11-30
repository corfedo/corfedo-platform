using Corfedo.Contracts.Hosting;
using Corfedo.Troupe;
using Corfedo.Troupe.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Runtime.Hosting.Composition;

/// <summary>
/// Authentication and authorization of browser sessions and bearer tokens. This component owns the ASP.NET authentication services: the
/// components that add schemes register them through the framework's options, and schemes resolved on demand through an
/// <see cref="IAuthenticationSchemeSource"/>. Authentication is composed explicitly after ingress, so the marker prevents WebApplication from
/// inserting it earlier. Endpoints that carry <see cref="AnonymousEndpoint"/> are not authenticated.
/// </summary>
public sealed class RequestAuthentication : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<PublicIngress>();
        component.Services(services =>
        {
            // Registered before the framework's services, whose provider registration then keeps this one.
            services.AddSingleton<IAuthenticationSchemeProvider, RequestAuthenticationSchemes>();
            services.AddAuthentication();
            services.AddAuthorization();
        });
        component.Use(Stages.Authentication, application =>
        {
            application.Properties["__AuthenticationMiddlewareSet"] = true;
            application.UseWhen(http => http.GetEndpoint()?.Metadata.GetMetadata<AnonymousEndpoint>() is null, branch => branch.UseAuthentication());
        });
        component.Use(Stages.Authorization, application => application.UseAuthorization());
    }
}
