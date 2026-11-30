using Corfedo.Contracts.Hosting;
using Corfedo.Features.Access.Groups;
using Corfedo.Features.Access.Members;
using Corfedo.Features.Access.Scim.Endpoint;
using Corfedo.Features.Access.Scim.Users;
using Corfedo.Identity.Composition;
using Corfedo.Runtime.Changes.Composition;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Runtime.Hosting.Composition;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling.Composition;
using Corfedo.Runtime.Scheduling;
using Corfedo.Runtime.Snapshots.Composition;
using Corfedo.Troupe.AspNetCore;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Access.Scim.Composition;

/// <summary>
/// The scim role's share of Access: the SCIM endpoint of workspace directories on the public ingress, which checks credentials against a
/// snapshot store of each workspace's directories and their working credentials, with SCIM error bodies for the requests ingress rejects under
/// <c>/scim</c>; the provisioning of directory users into memberships, which revokes credentials through the OAuth stores and publishes member
/// removals; and the job that applies a directory's staged users.
/// </summary>
public sealed class ScimProvisioning : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<PublicIngress>().Requires<ChangeFeed>().Requires<ProductDatabase>().Requires<OperationInvocation>().Requires<OAuthStores>()
            .Requires<DurableEvents>();
        component.Services(services => services.AddScoped<TenantAccessRevisionUpdater>().AddScoped<MemberRemoval>().AddScoped<GroupRemoval>()
            .AddScoped<ScimChanges>().AddScoped<ScimUserProvisioning>());
        component.Contribute<PlatformWork>(work => work.AddJob<ApplyScimDirectoryUsers, ScimUserApplicationExecutor>(ScimUserApplication.Definition,
            job => job.Lease(TimeSpan.FromMinutes(2))));
        component.Services(services => services.AddSingleton(new IngressFailureFormat { PathPrefix = ScimEndpoint.PathPrefix, Rejection = ScimErrors.Rejection }));
        SnapshotStores.Add<Guid, ScimVerificationWorkspace, ScimVerificationSource>(component);
        component.Endpoints(ScimEndpoint.Map);
    }
}
