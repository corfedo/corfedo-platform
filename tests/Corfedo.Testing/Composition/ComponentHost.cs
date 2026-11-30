using Corfedo.Contracts.Hosting;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Troupe;
using Corfedo.Troupe.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Testing.Composition;

/// <summary>
/// Composes <typeparamref name="TComponent"/> and its requirements under a test-owned root, with in-memory configuration and the platform's
/// stage order. The test's services are the root's, so the manifest records them as test-owned; replacements of component registrations are
/// <see cref="TestOverrides.ReplaceForTest{TService}(IHostApplicationBuilder, string, ServiceDescriptor, object?, Type?)"/> calls in
/// <c>overrides</c>, which runs after composition and before it is finalized.
/// </summary>
public static class ComponentHost
{
    /// <summary>The test owner name of the root and of the overrides: <c>test:components</c> in the manifest.</summary>
    public const string Owner = "components";

    /// <summary>Composes on <paramref name="builder"/>, a <c>HostApplicationBuilder</c> or a <c>WebApplicationBuilder</c>, and finalizes the composition.</summary>
    public static CompositionManifest Compose<TComponent>(IHostApplicationBuilder builder, IReadOnlyDictionary<string, string?> configuration,
        Action<IServiceCollection>? services = null, Action<IHostApplicationBuilder>? overrides = null) where TComponent : IComponent, new()
    {
        builder.Configuration.AddInMemoryCollection(configuration);
        var manifest = builder.ComposeForTest(root =>
        {
            root.Requires<TComponent>();
            if (services is not null) root.Services(services);
        }, Stages.Order, Owner);
        ApplyWork(builder, manifest);
        overrides?.Invoke(builder);
        return builder.FinalizeForTest();
    }

    // Applies the components' Corfedo Work contributions as the platform host does: the store's host when the composition has one, otherwise
    // only signals. A component slice publishes no events, so it gets no generated subscription list.
    private static void ApplyWork(IHostApplicationBuilder builder, CompositionManifest manifest)
    {
        if (!manifest.ContributorsTo<PlatformWork>().Any())
            return;

        var work = new PlatformWork { Services = builder.Services, Configuration = builder.Configuration, HasStore = manifest.Composes<DurableWork>() };
        builder.ApplyContributions(work);
        work.AddHost();
    }

    /// <summary>Composes on an empty host builder that validates scopes and the container on build, and builds the host without starting it.</summary>
    public static IHost Build<TComponent>(IReadOnlyDictionary<string, string?> configuration, Action<IServiceCollection>? services = null,
        Action<IHostApplicationBuilder>? overrides = null) where TComponent : IComponent, new()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new());
        Compose<TComponent>(builder, configuration, services, overrides);
        return builder.Build();
    }
}
