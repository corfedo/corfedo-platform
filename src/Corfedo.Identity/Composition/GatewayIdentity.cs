using Corfedo.Contracts.Repositories;
using Corfedo.Identity.ClientConnections;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Troupe;

namespace Corfedo.Identity.Composition;

/// <summary>
/// The Gateway's identity operations over the OAuth stores, the API key limits and the issuer egress policy, and the subscription to
/// repository deletions that removes a deleted repository from client connection selections.
/// </summary>
public sealed class GatewayIdentity : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<IdentitySettings>().Requires<OAuthStores>().Requires<IssuerEgressSettings>().Requires<DurableWork>();
        component.Contribute<PlatformWork>(work =>
            work.AddSubscription<RepositoryDeletionRequested, IdentityEventHandler>(IdentitySubscriptions.DeletionRequested));
    }
}
