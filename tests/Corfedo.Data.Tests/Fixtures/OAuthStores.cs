using Corfedo.Data.Execution;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Testing.Execution;
using Corfedo.Testing.Composition;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenIddict.Abstractions;

namespace Corfedo.Data.Tests.Fixtures;

/// <summary>
/// The <see cref="Corfedo.Identity.Composition.OAuthStores"/> component over the product context, in a process hosting no operations. Every
/// service scope is an invocation bound to one access scope: an actor's tenant operation or a trusted identity operation.
/// </summary>
internal static class OAuthStores
{
    public static StoreServices Create(string connectionString, DatabaseAccessScope scope) => new(ComponentHost.Build<Corfedo.Identity.Composition.OAuthStores>(
        new Dictionary<string, string?> { ["ConnectionStrings:Corfedo"] = connectionString },
        services => services.AddLogging().AddSingleton(new HostedOwners([])).AddSingleton(new OperationCatalogue([]))), scope);

    public static async Task<string> RegisterNativeClientAsync(IServiceProvider services, string clientId = "native")
    {
        await using var scope = services.CreateAsyncScope();
        var apps = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
        return (await apps.GetIdAsync(await apps.CreateAsync(new OpenIddictApplicationDescriptor
        {
            ClientId = clientId, ClientType = OpenIddictConstants.ClientTypes.Public,
            ApplicationType = OpenIddictConstants.ApplicationTypes.Native,
            RedirectUris = { new Uri("http://localhost/callback") }, Permissions = { OpenIddictConstants.Permissions.Endpoints.Token }
        })))!;
    }

    /// <summary>The composed host's services, whose scopes are bound to the access scope, disposed with the host.</summary>
    public sealed class StoreServices(IHost host, DatabaseAccessScope access) : IServiceProvider, IAsyncDisposable
    {
        private readonly BoundScopes _scopes = new(host.Services, access);

        public object? GetService(Type serviceType) => serviceType == typeof(IServiceScopeFactory) ? _scopes : host.Services.GetService(serviceType);

        public async ValueTask DisposeAsync()
        {
            if (host is IAsyncDisposable disposable) await disposable.DisposeAsync();
            else host.Dispose();
        }
    }

    private sealed class BoundScopes(IServiceProvider services, DatabaseAccessScope access) : IServiceScopeFactory
    {
        public IServiceScope CreateScope()
        {
            var scope = services.CreateScope();
            if (access.Kind == DatabaseAccessKind.Tenant) ActorOperation.Bind(scope.ServiceProvider, Actor(access));
            else ActorOperation.BindNonActor(scope.ServiceProvider, access.Kind, access.TenantId);
            return scope;
        }

        // An actor's authority within the scope's tenant; only the tenant and actor reach the product context.
        private static InvocationAuthority Actor(DatabaseAccessScope access) => new()
        {
            Selection = ResourceSelection.All, ContinuityId = Guid.NewGuid(), Permissions = DelegatedPermissions.ActiveAll,
            ValidUntil = DateTimeOffset.UtcNow.AddMinutes(5), ActorId = access.ActorId!.Value, TenantId = access.TenantId!.Value,
            Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Browser, Origin = InvocationChannel.Browser, CredentialReference = Guid.NewGuid() }
        };
    }
}
