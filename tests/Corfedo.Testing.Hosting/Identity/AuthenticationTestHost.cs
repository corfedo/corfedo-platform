using Corfedo.Runtime.Persistence;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Host.Roles;
using Corfedo.Host.Transport;
using Corfedo.Identity.Composition;
using Corfedo.Identity.Sessions;
using Corfedo.Testing.Changes;
using Corfedo.Testing.Postgres;
using Corfedo.Troupe.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Testing.Hosting.Identity;

/// <summary>
/// The sessions of browser sign-in in a process of their own: a slice of <see cref="BrowserSignIn"/> within the <c>issuer</c> profile over the
/// test database's runtime and authentication connections, following the change feed, with the public listener on a free port and the
/// operation catalogue. An interceptor captures the authentication context's commands.
/// </summary>
public sealed class AuthenticationTestHost(IHost host, ProfileFiles files) : IAsyncDisposable
{
    public AuthenticationSessions Sessions => host.Services.GetRequiredService<AuthenticationSessions>();

    public static async Task<AuthenticationTestHost> StartAsync(PostgresDatabase database, IInterceptor? interceptor = null)
    {
        var files = new ProfileFiles();
        IHost? host = null;
        try
        {
            var authentication = await database.CreateAuthenticationConnectionAsync();
            host = ProfileHost.BuildWebSlice("issuer", root => root.Requires<BrowserSignIn>().Requires<PublicListener>().Requires<OperationCatalogueComponent>(),
                ProfileHost.Configuration(files, OidcTestWorkspace.Hosting, await database.CreateRuntimeConnectionAsync(), authentication),
                (builder, _) =>
                {
                    if (interceptor is not null)
                        // The production authentication database from the configured connection, with the interceptor added.
                        builder.ReplaceForTest<AuthenticationDatabase>(ProfileHost.Owner, ServiceDescriptor.Singleton(provider => new AuthenticationDatabase
                        {
                            Options = new DbContextOptionsBuilder<CorfedoDbContext>(ProductDatabaseOptions.Create(
                                provider.GetRequiredService<DatabaseConnections>().RequireAuthentication().ConnectionString)).AddInterceptors(interceptor).Options
                        }));
                });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await host.StartAsync(timeout.Token);
            await FeedClocks.ReadyAsync(host.Services);
            return new(host, files);
        }
        catch
        {
            host?.Dispose();
            files.Dispose();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await host.StopAsync(timeout.Token); }
        finally
        {
            host.Dispose();
            files.Dispose();
        }
    }
}
