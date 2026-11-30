using Corfedo.Identity.SignIn;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Execution;
using Corfedo.Testing.Postgres;
using Corfedo.Troupe;
using Corfedo.Troupe.Testing;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Testing.Hosting.Access;

/// <summary>
/// A declared profile that carries the Gateway, composed in process through <see cref="ProfileHost"/>: <see cref="Gateway"/> alone, the Gateway
/// with the AI API (<see cref="GatewayAndAiApi"/>), or every role (<see cref="Combined"/>); an AI Executor host composes <see cref="AiExecutor"/> and a
/// script host <see cref="AiScripts"/>.
/// The host is built, not started.
/// </summary>
public static class AccessTestHost
{
    public const string Gateway = "gateway";
    public const string GatewayAndAiApi = "identity-and-resources";
    public const string AiExecutor = "ai-executor";
    public const string AiScripts = "ai-scripts";
    public const string Combined = "combined";

    /// <summary>
    /// Composes <paramref name="profile"/> over <paramref name="database"/> with the runtime connection (or <paramref name="connection"/>) and an
    /// authentication connection. <paramref name="register"/> adds test-owned services, given the owners the profile hosts;
    /// <paramref name="interceptor"/> intercepts the product context; <paramref name="configuration"/> adds or changes settings values;
    /// <paramref name="overrides"/> replaces externals through <c>ReplaceForTest</c>. The host reads <paramref name="files"/>, or files of its own,
    /// and deletes them when it is disposed.
    /// </summary>
    public static async Task<ProfileApplication> BuildAsync(PostgresDatabase database, Action<IServiceCollection, HostedOwners>? register = null,
        IInterceptor? interceptor = null, string profile = Gateway, IReadOnlyDictionary<string, string?>? configuration = null,
        Action<IHostApplicationBuilder>? overrides = null, string? connection = null, ProfileFiles? files = null)
    {
        var runtime = connection ?? await database.CreateRuntimeConnectionAsync();
        // Engine authentication reaches the product database the way runtime operations do, through a supplied connection's host and port.
        var reached = new Npgsql.NpgsqlConnectionStringBuilder(runtime);
        var authentication = new Npgsql.NpgsqlConnectionStringBuilder(await database.CreateAuthenticationConnectionAsync())
            { Host = reached.Host, Port = reached.Port }.ConnectionString;
        return Build(runtime, authentication, register, interceptor, profile, configuration, overrides, files);
    }

    /// <summary>
    /// Composes <paramref name="profile"/> as <see cref="BuildAsync"/> does over the product and authentication connections, or with
    /// <paramref name="slice"/> the components that root requires, a web slice within <paramref name="profile"/>.
    /// </summary>
    public static ProfileApplication Build(string connection, string authentication, Action<IServiceCollection, HostedOwners>? register = null,
        IInterceptor? interceptor = null, string profile = Gateway, IReadOnlyDictionary<string, string?>? configuration = null,
        Action<IHostApplicationBuilder>? overrides = null, ProfileFiles? files = null, Action<IRoleBuilder>? slice = null)
    {
        files ??= new ProfileFiles();
        try
        {
            var values = Configuration(files, connection, authentication, configuration);
            Action<IHostApplicationBuilder, CompositionManifest> configure = (builder, manifest) =>
            {
                builder.TestServices(ProfileHost.Owner, services =>
                {
                    services.AddSingleton<RecordingSubscriber>().AddSingleton<IChangeFeedSubscriber>(provider => provider.GetRequiredService<RecordingSubscriber>())
                        .AddSingleton<OperationCapture>();
                    register?.Invoke(services, Owners(manifest));
                });
                if (interceptor is not null) builder.InterceptProductDatabase(interceptor);
                overrides?.Invoke(builder);
            };
            var app = slice is null ? ProfileHost.Build(profile, values, configure, null) : ProfileHost.BuildWebSlice(profile, slice, values, configure);
            return new ProfileApplication(app, files);
        }
        catch { files.Dispose(); throw; }
    }

    /// <summary>
    /// The values of an access host: the profile host values with workspace hosts under <see cref="Identity.OAuth.OAuthWorld.Hosting"/>, issuers on
    /// loopback, and the test's values on top.
    /// </summary>
    public static ProfileValues Configuration(ProfileFiles files, string connection, string authentication,
        IReadOnlyDictionary<string, string?>? configuration = null) =>
        ProfileHost.Configuration(files, Identity.OAuth.OAuthWorld.Hosting, connection, authentication, configuration, new Dictionary<string, string?>
        {
            ["Identity:IssuerEgress:Mode"] = nameof(IssuerEgressMode.AllowPrivateNetwork),
            ["Workload:Addresses:gateway"] = "https://gateway.invalid:8443", ["Workload:Addresses:ai-api"] = "https://ai-api.invalid:8443",
            ["Workload:Addresses:ai-scripts"] = "https://ai-scripts.invalid:8443"
        });

    /// <summary>The owners whose operation host components <paramref name="manifest"/> composes.</summary>
    public static HostedOwners Owners(CompositionManifest manifest) => new(Corfedo.Generated.Operations.Hosts
        .Where(host => manifest.Contributors.Any(entry => entry.Owner.Type == host.Host)).Select(host => host.Owner));
}
