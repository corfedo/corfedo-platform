using Corfedo.Contracts.Hosting;
using Corfedo.Identity.Admission;
using Corfedo.Runtime.Hosting.Composition;
using Corfedo.Troupe;
using Corfedo.Troupe.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Corfedo.Identity.Composition;

/// <summary>
/// Admission of endpoints that carry a <c>ChannelAdmission</c> label, in one stage after authentication, through the admission each channel's
/// component registers for its credentials (<see cref="BrowserAdmission"/>, the token validation of the API and MCP). Required by the components
/// that register admissions; a request rejected for plain HTTP gets the ingress failure body.
/// </summary>
public sealed class ChannelAdmissionStage : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<PublicIngress>().Requires<RequestAuthentication>();
        component.Use(Stages.Admission, application => Use(application, IngressFailureFormats.For(application.ApplicationServices)));
    }

    /// <summary>
    /// The admission middleware (<see cref="ChannelAdmissionMiddleware"/>), after routing, host resolution and authentication.
    /// <paramref name="httpsFailure"/> writes the body of a request rejected because its effective scheme is not HTTPS.
    /// </summary>
    internal static void Use(IApplicationBuilder application, Func<HttpContext, string, Task>? httpsFailure = null) =>
        application.Use(next => new ChannelAdmissionMiddleware(next, httpsFailure).InvokeAsync);
}
