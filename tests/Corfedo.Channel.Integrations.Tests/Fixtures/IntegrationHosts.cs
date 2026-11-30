using System.Security.Cryptography;
using Corfedo.Channel.Integrations.Runs.Composition;
using Corfedo.Channel.Integrations.Slack.Composition;
using Corfedo.Channel.Integrations.Teams.Composition;
using Corfedo.Contracts.Execution;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Slack;
using Corfedo.Testing.Teams;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SlackWebApiComponent = Corfedo.Features.Integrations.Slack.Composition.SlackWebApi;
using TeamsConnectorComponent = Corfedo.Features.Integrations.Teams.Composition.TeamsConnector;
using TeamsEntraComponent = Corfedo.Features.Integrations.Teams.Composition.TeamsEntra;

namespace Corfedo.Channel.Integrations.Tests.Fixtures;

/// <summary>
/// The <c>identity-and-resources</c> profile, which hosts the Gateway and the AI API, and a slice of the integrations role's components within
/// the <c>integrations</c> profile, over one database. The slice's calls reach the AI API through the integrations role's composed Gateway
/// client over the other process's internal listener, with the integrations workload certificate of that process's profile files. Slack's Web API
/// goes to the Slack fake. Every process encrypts with <see cref="SecretKey"/>, so each reads the secrets another stores. <see cref="Services"/>
/// are the integrations process's.
/// </summary>
internal sealed class IntegrationHosts : IHost
{
    /// <summary>The product secret key of every process of a test.</summary>
    public static readonly byte[] SecretKey = RandomNumberGenerator.GetBytes(32);

    private const string SecretKeyId = "integrations-test";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IntegrationHosts(ProfileApplication gateway, IHost integrations, ProfileFiles files) =>
        (Gateway, Integrations, _files) = (gateway, integrations, files);

    private readonly ProfileFiles _files;
    public ProfileApplication Gateway { get; }
    public IHost Integrations { get; }
    public IServiceProvider Services => Integrations.Services;

    /// <summary>The Gateway process's invoker, for the operations a test calls as an administrator or another channel.</summary>
    public OperationInvoker Invoker => Gateway.Services.GetRequiredService<OperationInvoker>();

    /// <summary>
    /// Starts the Gateway and AI API process with <paramref name="configuration"/> and a slice of <paramref name="components"/> (by default
    /// <see cref="SlackIntegration"/> with the <see cref="IntegrationsInbound"/> it requires) with <paramref name="sliceConfiguration"/>. A test that injects failures into the slice's calls supplies
    /// <paramref name="gateway"/>, which wraps a client of the other process's invoker that replaces the composed one. The Gateway serves its
    /// authorization snapshots once its change feed has been read.
    /// </summary>
    public static Task<IntegrationHosts> StartAsync(IdentityFixture fixture, SlackFake slack, IReadOnlyDictionary<string, string?>? configuration = null,
        Func<IGateway, IGateway>? gateway = null, Action<IRoleBuilder>? components = null, IReadOnlyDictionary<string, string?>? sliceConfiguration = null) =>
        StartAsync(fixture, builder => builder.RouteHttpClient<SlackWebApiComponent, SlackWebApi>(slack.CreateHttpHandler), configuration, gateway,
            components ?? (root => root.Requires<SlackIntegration>()), sliceConfiguration);

    /// <summary>
    /// Starts the Gateway and AI API process and a slice of <see cref="TeamsIntegration"/>, whose calls to Microsoft (Entra and the Bot Connector)
    /// reach <paramref name="teams"/> in both processes, as <see cref="StartAsync(IdentityFixture, SlackFake, IReadOnlyDictionary{string, string?}?, Func{IGateway, IGateway}?, Action{IRoleBuilder}?, IReadOnlyDictionary{string, string?}?)"/>
    /// does for Slack. <paramref name="components"/> replaces the slice's components.
    /// </summary>
    public static Task<IntegrationHosts> StartAsync(IdentityFixture fixture, TeamsFake teams, IReadOnlyDictionary<string, string?>? configuration = null,
        Action<IRoleBuilder>? components = null, IReadOnlyDictionary<string, string?>? sliceConfiguration = null) =>
        StartAsync(fixture, builder =>
        {
            builder.RouteHttpClient<TeamsEntraComponent, TeamsEntra>(teams.CreateHttpHandler);
            builder.RouteHttpClient<TeamsConnectorComponent, TeamsConnector>(teams.CreateHttpHandler);
        }, configuration, null, components ?? (root => root.Requires<TeamsIntegration>()), sliceConfiguration);

    private static async Task<IntegrationHosts> StartAsync(IdentityFixture fixture, Action<IHostApplicationBuilder> routes,
        IReadOnlyDictionary<string, string?>? configuration, Func<IGateway, IGateway>? gateway, Action<IRoleBuilder> components,
        IReadOnlyDictionary<string, string?>? sliceConfiguration)
    {
        var resources = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway, profile: AccessTestHost.GatewayAndAiApi,
            configuration: configuration, files: Files(), overrides: routes);
        var files = Files();
        IHost? integrations = null;
        try
        {
            await resources.StartAsync(Ct);
            var calls = resources.Files.CallerIdentity(PlatformRole.Integrations);
            calls["Workload:Addresses:ai-api"] = resources.ListenerAddress(Uri.UriSchemeHttps).ToString();
            foreach (var (key, value) in sliceConfiguration ?? new Dictionary<string, string?>()) calls[key] = value;
            var values = AccessTestHost.Configuration(files, await fixture.Database.CreateRuntimeConnectionAsync(),
                await fixture.Database.CreateAuthenticationConnectionAsync(), calls);
            // Invocation, which the components require, takes the process's catalogue and hosted owners from the application.
            integrations = ProfileHost.BuildSlice("integrations", root =>
            {
                root.Requires<Corfedo.Host.Roles.OperationCatalogueComponent>().Requires<Corfedo.Host.Transport.IntegrationsCalls>()
                    .Requires<Corfedo.Host.Roles.IntegrationsHost>();
                components(root);
            }, values, (builder, _) =>
            {
                routes(builder);
                if (gateway is not null)
                    builder.ReplaceGateway(PlatformRole.Integrations, gateway(new LocalGateway(resources.Services.GetRequiredService<OperationInvoker>(),
                        Workloads.Caller(PlatformRole.Integrations)!)));
            });
            await integrations.StartAsync(Ct);
            var hosts = new IntegrationHosts(resources, integrations, files);
            var clock = resources.Services.GetRequiredService<ChangeFeedClock>();
            for (var deadline = DateTime.UtcNow.AddSeconds(10); !clock.IsFresh; await Task.Delay(50, Ct))
                if (DateTime.UtcNow >= deadline) throw new TimeoutException("The Gateway's change feed was not read within 10 seconds.");
            return hosts;
        }
        catch
        {
            integrations?.Dispose();
            files.Dispose();
            await resources.DisposeAsync();
            throw;
        }
    }

    /// <summary>The files of one process, whose active product secret key is <see cref="SecretKey"/>.</summary>
    public static ProfileFiles Files()
    {
        var files = new ProfileFiles();
        files.ActivateSecretKey(SecretKeyId, SecretKey);
        return files;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await Gateway.StartAsync(cancellationToken);
        await Integrations.StartAsync(cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await Integrations.StopAsync(cancellationToken);
        await Gateway.StopAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await Integrations.StopAsync(timeout.Token); }
            finally
            {
                Integrations.Dispose();
                _files.Dispose();
            }
        }
        finally { await Gateway.DisposeAsync(); }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
