using Corfedo.Identity.NetworkPolicies;
using Corfedo.Identity.Sessions;
using Corfedo.Identity.SignIn;
using Corfedo.Runtime.Hosting.Composition;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Security.Composition;
using Corfedo.Runtime.Snapshots.Composition;
using Corfedo.Troupe;

namespace Corfedo.Identity.Composition;

/// <summary>
/// Upstream OIDC sign-in, browser tickets and data protection in the authentication database (<c>ConnectionStrings:Authentication</c>), shared
/// by Web and the issuer: both start sign-ins and read the shared session cookie. The issuer completes them (<see cref="SignInCompletion"/>).
/// </summary>
public sealed class BrowserSignIn : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<PublicIngress>().Requires<RequestAuthentication>().Requires<ProductDatabase>().Requires<ProductSecrets>()
            .Requires<IssuerEgressSettings>();
        component.ReadsConfiguration("ConnectionStrings:Authentication");
        component.Services(services => services.AddAuthenticationDatabase().AddSharedBrowserStorage().AddCorfedoOidc());
        // After the sources, which the storage registers over the authentication database.
        SnapshotStores.Add<string, StoredBrowserTicket, BrowserTicketSource>(component);
        SnapshotStores.Add<Guid, StoredBrowserSession, BrowserSessionSource>(component);
        SnapshotStores.Add<Guid, TenantSignInPolicy, TenantSignInPolicySource>(component);
        SnapshotStores.Add<Guid, TenantNetworkAccess, TenantNetworkPolicySource>(component);
        SnapshotStores.Add<Guid, SignInConnectionTrust, SignInConnectionTrustSource>(component);
    }
}
