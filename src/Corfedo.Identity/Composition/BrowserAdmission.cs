using Corfedo.Contracts.Execution;
using Corfedo.Identity.Admission;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Identity.Composition;

/// <summary>
/// The admissions of Web's <c>ChannelAdmission</c> labels on the Browser channel: the browser session cookie, read through browser sign-in's
/// sessions, and the setup session cookie, each within the invocation lifetimes.
/// </summary>
public sealed class BrowserAdmission : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<ChannelAdmissionStage>().Requires<BrowserSignIn>().Requires<OperationInvocation>();
        component.Services(services => services
            .AddKeyedSingleton<IChannelAdmission, BrowserSessionAdmission>(ChannelAdmissions.Key(InvocationChannel.Browser, ChannelCredential.Default))
            .AddKeyedSingleton<IChannelAdmission, SetupSessionAdmission>(ChannelAdmissions.Key(InvocationChannel.Browser, ChannelCredential.Setup)));
    }
}
