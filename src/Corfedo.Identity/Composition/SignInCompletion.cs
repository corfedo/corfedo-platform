using Corfedo.Identity.SignIn;
using Corfedo.Identity.SignIn.Completion;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Troupe;
using Corfedo.Troupe.AspNetCore;

namespace Corfedo.Identity.Composition;

/// <summary>
/// The sign-in callbacks (<c>/oauth/callback/*</c>), owned by the issuer: it completes every sign-in, whether Web or its authorization page
/// started it, creates the session and admits it, or records a test sign-in, through the issuer's Gateway client, which the issuer role
/// composes. Web needs the issuer at its origin, in its process or another one that ingress routes the callbacks to.
/// </summary>
public sealed class SignInCompletion : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<BrowserSignIn>().Requires<OperationInvocation>();
        component.Services(services => services.AddIssuerSignIn());
        component.Endpoints(endpoints => endpoints.MapSignInCallbacks());
    }
}
