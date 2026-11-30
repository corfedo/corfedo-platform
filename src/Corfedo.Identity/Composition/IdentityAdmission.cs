using Corfedo.Identity.Admission;
using Corfedo.Identity.Setup;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Identity.Composition;

/// <summary>
/// The invoking browser session's admission evidence and the invoking setup session's authority, which membership admission and the setup
/// and recovery operations read.
/// </summary>
public sealed class IdentityAdmission : IComponent
{
    public void Compose(IComponentBuilder component) => component.Services(services =>
        services.AddScoped<ISessionAdmissionEvidence, BrowserAdmissionEvidence>().AddScoped<ISetupAuthority, SetupSessionAuthority>());
}
