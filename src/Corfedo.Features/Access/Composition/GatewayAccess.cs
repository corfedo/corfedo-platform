using Corfedo.Features.Access.Groups;
using Corfedo.Features.Access.Members;
using Corfedo.Features.Access.Scim.Users;
using Corfedo.Features.Access.Scim;
using Corfedo.Features.Repositories.Composition;
using Corfedo.Features.Settings;
using Corfedo.Identity.Composition;
using Corfedo.Runtime.Audit.Composition;
using Corfedo.Runtime.Hosting.Composition;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling.Composition;
using Corfedo.Runtime.Scheduling;
using Corfedo.Runtime.Security.Composition;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Access.Composition;

/// <summary>
/// The Gateway's access and tenant settings: the tenant access revision updater that access mutations call, member removal, the members a
/// directory's Required state keeps out, a directory's state changes and detachment, and the tenant settings writer.
/// Setup, sign-in connection and slug operations read the hosting section, product secrets and the issuer egress policy; membership
/// admission and the setup and recovery operations read identity admission. The credential masking setting and its read take the masking
/// ceiling from the repository options; the tenant read shows the deployment's audit retention. A directory that starts syncing requests the
/// scim role's job that applies its staged users.
/// </summary>
public sealed class GatewayAccess : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<HostingSettings>().Requires<RepositorySettings>().Requires<ProductSecrets>().Requires<IssuerEgressSettings>()
            .Requires<IdentityAdmission>().Requires<AuditSettings>()
            .Requires<DurableEvents>();
        component.Services(services => services.AddScoped<TenantAccessRevisionUpdater>().AddScoped<MemberRemoval>().AddScoped<GroupRemoval>()
            .AddScoped<TenantSettingsWriter>().AddScoped<ScimCoverage>().AddScoped<ScimDirectoryLifecycle>());
        component.Contribute<PlatformWork>(work => work.AddJobDefinition(ScimUserApplication.Definition));
    }
}
