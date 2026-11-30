using Corfedo.Ai.Execution.Loop;
using Corfedo.Ai.Execution.Composition;
using Corfedo.Ai.Providers.Connectivity;
using Corfedo.Ai.Runs;
using Corfedo.Ai.Runs.Composition;
using Corfedo.Contracts.Configuration;
using Corfedo.Contracts.Execution;
using Corfedo.Features.Access.Composition;
using Corfedo.Features.Fleet.Composition;
using Corfedo.Features.Indexing.Composition;
using Corfedo.Features.Integrations.Slack;
using Corfedo.Features.Integrations.Slack.Composition;
using Corfedo.Features.Integrations.Teams.Composition;
using Corfedo.Features.Maintenance.Composition;
using Corfedo.Features.Search.Composition;
using Corfedo.Features.Sources.Composition;
using Corfedo.Host.Composition;
using Corfedo.Host.Roles;
using Corfedo.Host.Transport;
using Corfedo.Identity.Composition;
using Corfedo.Intelligence.Composition;
using Corfedo.Troupe;
using Corfedo.Troupe.Testing;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling.Composition;
using Corfedo.Runtime.Security.Composition;
using Corfedo.Work;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenIddict.Server;

namespace Corfedo.Host.Tests.Composition;

/// <summary>Invariants of every declared serving profile, read from its finalized composition manifest.</summary>
[Trait("Category", "Unit")]
public sealed class ProfileInvariantTests(ProfileInvariantTests.Profiles profiles) : IClassFixture<ProfileInvariantTests.Profiles>
{
    [Fact]
    public void Processes_without_AI_compose_no_provider_client_run_starts_or_executions()
    {
        foreach (var name in new[] { "issuer", "webhooks", "api", "mcp" })
            Assert.DoesNotContain(profiles[name].Manifest.Services, s => s.Active
                && (s.ServiceType == typeof(ProviderHttp) || s.ServiceType == typeof(RunStarts) || s.ServiceType == typeof(AgentLoop)));
    }

    [Fact]
    public void Each_process_holds_only_its_share_of_issuer_and_secret_material()
    {
        Assert.DoesNotContain(profiles["web"].Manifest.Services, s => s.Active && s.ServiceType.IsGenericType
            && s.ServiceType.GetGenericArguments().Contains(typeof(OpenIddictServerOptions)));
        // The issuer's key set and the product secret key directory are loaded only by the components that hold them.
        foreach (var name in new[] { "api", "mcp" })
        {
            var profile = profiles[name];
            Assert.False(profile.Manifest.Composes<ProductSecrets>(), $"{name}: ProductSecrets");
            Assert.False(profile.Manifest.Composes<OAuthIssuer>(), $"{name}: OAuthIssuer");
            Assert.DoesNotContain(profile.Manifest.Configuration, read => read.Section is "Identity:OAuth:KeySetFile" or "Secrets:KeyDirectory");
        }
        var webhooks = profiles["webhooks"];
        Assert.All(webhooks.Manifest.Services.Where(s => s.Active && s.ServiceType == typeof(SlackSecretShare)),
            s => Assert.Equal(typeof(WebhooksSlack), s.Owner.Type));
        Assert.Equal([SlackSecretShare.SigningSecrets], webhooks.Shares);
    }

    [Fact]
    public void A_process_signals_through_its_work_store_or_without_one_runs_no_work_host()
    {
        foreach (var profile in profiles.All)
        {
            var services = profile.Manifest.Services.Where(s => s.Active).ToArray();
            var store = profile.Manifest.Composes<DurableWork>();
            Assert.True(services.Any(s => s.ServiceType == typeof(IWorkStore)) == store, $"{profile.Name}: store");
            // The store's own signals, or the signals alone that DurableWorkSignals registers, never the application's.
            var signals = services.Where(s => s.ServiceType == typeof(IWorkSignals)).ToArray();
            Assert.True(signals.Length == (store || profile.Manifest.Composes<DurableWorkSignals>() ? 1 : 0), $"{profile.Name}: signals");
            Assert.All(signals, s => Assert.Equal(store ? typeof(DurableWork) : typeof(DurableWorkSignals), s.Owner.Type));
            if (store) continue;
            Assert.All(profile.Manifest.ContributorsTo<PlatformWork>(), owner => Assert.Equal(typeof(DurableWorkSignals), owner.Type));
            Assert.Equal(0, profile.AdapterHostedServices);
        }
        Assert.False(profiles["webhooks"].Manifest.Composes<DurableWork>());
        Assert.True(profiles["combined"].Manifest.Composes<WebhooksTeams>());
    }

    [Fact]
    public void Application_registrations_are_only_host_defaults_and_adapters()
    {
        var defaults = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = Environments.Production })
            .Services.Select(d => d.ServiceType).ToHashSet();
        foreach (var profile in profiles.All)
        {
            var application = profile.Manifest.Services.Where(s => s.Active && s.Owner.Kind == OwnerKind.Application).ToArray();
            var unexpected = application.Where(s => !defaults.Contains(s.ServiceType) && !Adapter(s, profile.AppliesWork))
                .Select(s => s.ServiceType.FullName).Distinct();
            Assert.True(!unexpected.Any(), $"{profile.Name}: {string.Join(", ", unexpected.Order(StringComparer.Ordinal))}");
            // The factory-registered hosted service the application owns is the Corfedo Work host.
            Assert.True(application.Count(s => s.ServiceType == typeof(IHostedService) && s.IsFactory) == profile.AdapterHostedServices,
                $"{profile.Name}: hosted services");
        }
    }

    // Besides the host defaults (what a bare WebApplication builder registers), the application owns registrations of these origins only.
    // Registrations a contribution's callback adds, such as the Worker's jobs and the subscriptions' handlers, are the contributing component's;
    // what an adapter registers outside the callbacks stays the application's.
    private static bool Adapter(ServiceRegistration registration, bool work) =>
        // Troupe's own services, among them its composition lifecycle hosted service.
        InPackage(registration.ServiceType, "Corfedo.Troupe") || InPackage(registration.ImplementationType, "Corfedo.Troupe")
        // The named-endpoint loader Troupe installs for Kestrel endpoint requirements.
        || registration.ServiceType == typeof(IPostConfigureOptions<KestrelServerOptions>)
        // The Corfedo Work host and the request-only job definitions the work adapter adds after all contributions, and the host's hosted
        // services, counted against their registrations.
        || work && (InPackage(registration.ServiceType, "Corfedo.Work") || registration.ServiceType == typeof(IHostedService) && registration.IsFactory);

    private static bool InPackage(Type? type, string package) => type is not null
        && (type.IsGenericType ? type.GetGenericArguments().Prepend(type) : [type]).Any(part => part.Assembly.GetName().Name is { } name
            && (name == package || name.StartsWith(package + ".", StringComparison.Ordinal)));

    [Fact]
    public void Every_settings_registration_has_exactly_one_configuration_read()
    {
        foreach (var profile in profiles.All)
        {
            var settings = profile.Manifest.Services.Where(s => s.Active)
                .SelectMany(s => s.ServiceType.IsGenericType ? s.ServiceType.GetGenericArguments().Prepend(s.ServiceType) : [s.ServiceType])
                .Where(type => !type.IsGenericTypeDefinition && (type.IsAssignableTo(typeof(ISettings)) || KeyBoundSettings.ContainsKey(type)))
                .Distinct().ToArray();
            Assert.NotEmpty(settings);
            foreach (var type in settings)
                if (KeyBoundSettings.TryGetValue(type, out var bound))
                    Assert.All(bound.Keys, key => Assert.True(
                        profile.Manifest.Configuration.Any(read => read.Section == key && read.Owner.Type == bound.Owner), $"{profile.Name}: {key}"));
                else Assert.True(profile.Manifest.Configuration.Count(read => read.OptionsType == type) == 1, $"{profile.Name}: {type.FullName}");
        }
    }

    // Settings whose component declares their keys one by one, so a configuration check rejects any other key of their section.
    private static readonly Dictionary<Type, (Type Owner, string[] Keys)> KeyBoundSettings = new()
    {
        [typeof(DatabaseConnections)] = (typeof(DatabaseConnectionSettings), ["ConnectionStrings:Corfedo", "ConnectionStrings:Authentication",
            "Database:PasswordFiles:Corfedo", "Database:PasswordFiles:Authentication"])
    };

    [Fact]
    public void Each_settings_value_is_registered_once_by_the_component_that_declares_it()
    {
        foreach (var profile in profiles.All)
            foreach (var read in profile.Manifest.Configuration.Where(read => read.OptionsType?.IsAssignableTo(typeof(ISettings)) == true))
            {
                var registrations = profile.Manifest.Services.Where(s => s.ServiceType == read.OptionsType && s.Key is null).ToArray();
                Assert.True(registrations is [{ Active: true } registration] && registration.Owner == read.Owner,
                    $"{profile.Name}: {read.OptionsType!.Name} registered by {string.Join(", ", registrations.Select(s => s.Owner.Name))}");
            }
        foreach (var profile in profiles.All)
            foreach (var (type, bound) in KeyBoundSettings)
                Assert.True(profile.Manifest.Services.Where(s => s.ServiceType == type && s.Key is null).ToArray() is [{ Active: true } registration]
                    && registration.Owner.Type == bound.Owner, $"{profile.Name}: {type.Name}");
        // Web resolves the invocation lifetimes for browser admission; the one registration is the invocation component's.
        Assert.Equal(typeof(OperationInvocation),
            profiles["web"].Manifest.Services.Single(s => s.Active && s.ServiceType == typeof(InvocationLifetimeOptions)).Owner.Type);
    }

    [Fact]
    public void The_internal_listener_serves_exposed_owners_and_the_engine_listener_serves_control()
    {
        var hosts = (IReadOnlyList<(PlatformRole Owner, Type Host)>)typeof(PlatformHost).Assembly.GetType("Corfedo.Generated.Operations")!
            .GetProperty("Hosts")!.GetValue(null)!;
        var exposed = hosts.Where(h => typeof(PlatformRole).GetField(h.Owner.ToString())!.IsDefined(typeof(ExposedOwnerAttribute), false))
            .Select(h => h.Host).ToHashSet();
        Assert.NotEmpty(exposed);
        foreach (var profile in profiles.All)
        {
            var composed = profile.Manifest.Contributors.Select(c => c.Owner.Type).ToHashSet();
            Assert.True(composed.Contains(typeof(InternalListener)) == composed.Overlaps(exposed), $"{profile.Name}: internal listener");
            Assert.True(composed.Contains(typeof(EngineListener)) == profile.Roles.Contains("control"), $"{profile.Name}: engine listener");
        }
    }

    // The owner components of each generated host: a profile composing the host composes all of them.
    private static readonly Dictionary<Type, Type[]> OwnerComponents = new()
    {
        [typeof(GatewayHost)] = [typeof(GatewaySearch), typeof(GatewayAccess), typeof(GatewayIdentity), typeof(GatewaySlack),
            typeof(GatewayIntelligence), typeof(Ai.Runs.Composition.RunBoundAuthority), typeof(GatewaySources)],
        [typeof(ControlHost)] = [typeof(ControlIndexing), typeof(ControlIndexingConsumer), typeof(IndexingRecovery), typeof(ControlFleet), typeof(ControlFleetConsumer),
            typeof(FleetHealth), typeof(EngineListener)],
        [typeof(WorkerHost)] = [typeof(WorkerScheduling), typeof(IntelligenceJobs), typeof(AdvisoryJobs), typeof(WeaknessJobs),
            typeof(MaintenanceJobs), typeof(SourceJobs)],
        [typeof(AiApiHost)] = [typeof(AiApiOwner)],
        [typeof(AiExecutorHost)] = [typeof(AiExecutorOwner), typeof(AiInstanceDispatch), typeof(AiExecutorCalls)],
        [typeof(AiScriptsHost)] = [typeof(Ai.Scripting.Composition.AiScriptsOwner), typeof(Ai.Runs.Composition.RunBoundAuthority), typeof(AiScriptsCalls)],
        [typeof(IntegrationsHost)] = [typeof(Corfedo.Channel.Integrations.Runs.Composition.IntegrationsInbound)],
        [typeof(WebhooksHost)] = [typeof(WebhooksSlack)],
        [typeof(ScimHost)] = [typeof(Features.Access.Scim.Composition.ScimProvisioning)],
    };

    [Fact]
    public void Profiles_composing_an_owner_host_compose_its_owner_components()
    {
        var hosts = (IReadOnlyList<(PlatformRole Owner, Type Host)>)typeof(PlatformHost).Assembly.GetType("Corfedo.Generated.Operations")!
            .GetProperty("Hosts")!.GetValue(null)!;
        Assert.Equal(hosts.Select(h => h.Host).ToHashSet(), OwnerComponents.Keys.ToHashSet());
        var hosted = new HashSet<Type>();
        foreach (var profile in profiles.All)
        {
            var composed = profile.Manifest.Contributors.Select(c => c.Owner.Type).ToHashSet();
            foreach (var (host, components) in OwnerComponents.Where(entry => composed.Contains(entry.Key)))
            {
                hosted.Add(host);
                var missing = components.Where(component => !composed.Contains(component)).Select(component => component.Name);
                Assert.True(!missing.Any(), $"{profile.Name}: {host.Name} without {string.Join(", ", missing)}");
            }
        }
        Assert.Equal(OwnerComponents.Keys.ToHashSet(), hosted);
    }

    /// <summary>Every declared profile composed with its declared configuration and finalized.</summary>
    public sealed class Profiles
    {
        public IReadOnlyList<Profile> All { get; } = [.. CompositionExtensions.DeclaredProfiles<PlatformComposition>().Select(declared =>
        {
            var builder = ServingProfiles.Builder(Path.GetTempPath(), declared.Name);
            PlatformHost.Configure(builder, declared.Name);
            var manifest = builder.FinalizeForTest();
            return new Profile(declared.Name, declared.Roles, manifest,
                [.. builder.Services.Where(d => d.ServiceType == typeof(SlackSecretShare)).Select(d => (SlackSecretShare)d.ImplementationInstance!)],
                builder.Services.Count(d => d.ServiceType == typeof(IHostedService) && InPackage(d.ImplementationFactory?.Method.DeclaringType, "Corfedo.Work")),
                manifest.Contributions.Any(contribution => contribution.TargetType == typeof(PlatformWork)));
        })];

        public Profile this[string name] => All.Single(p => p.Name == name);
    }

    /// <summary>
    /// A composed profile; <see cref="AdapterHostedServices"/> the hosted services Corfedo Work registers by factory, and
    /// <see cref="AppliesWork"/> when it has Corfedo Work contributions.
    /// </summary>
    public sealed record Profile(string Name, IReadOnlyList<string> Roles, CompositionManifest Manifest, IReadOnlyList<SlackSecretShare> Shares,
        int AdapterHostedServices, bool AppliesWork);
}
