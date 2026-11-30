using Corfedo.Troupe;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Corfedo.Runtime.Persistence.Composition;

namespace Corfedo.Host.Composition;

/// <summary>Composes a serving profile on a builder: Troupe's composition and the one Corfedo Work host with every contribution.</summary>
public static class PlatformHost
{
    /// <summary>
    /// Composes the declared serving profile named <paramref name="profile"/>. Application configuration comes from
    /// <c>CORFEDO_</c>-prefixed environment variables in place of the builder's unprefixed environment source, so unrelated
    /// variables such as <c>PROFILE</c> do not reach composition; the builder's <c>DOTNET_</c> and <c>ASPNETCORE_</c> sources stay.
    /// Replacing a source rebuilds the configuration providers, so values set through the configuration indexer before this
    /// call are discarded; configuration supplied before composition is added as a source.
    /// </summary>
    public static CompositionManifest Configure(WebApplicationBuilder builder, string profile)
    {
        var sources = ((IConfigurationBuilder)builder.Configuration).Sources;
        for (var index = 0; index < sources.Count; index++)
            if (sources[index] is EnvironmentVariablesConfigurationSource { Prefix: null or "" })
                sources[index] = new EnvironmentVariablesConfigurationSource { Prefix = PlatformConfiguration.EnvironmentPrefix };
        builder.Configuration["Profile"] = profile;
        var manifest = builder.AddTroupe<PlatformComposition>();
        ApplyAdapters(builder, manifest);
        return manifest;
    }

    /// <summary>
    /// Applies the contributions to the platform's application-owned builders after composition and before it is finalized: Corfedo Work's
    /// store, lease sources, jobs, subscriptions and host settings to a <see cref="PlatformWork"/> over the application's services and the
    /// generated subscription list, followed by the one Corfedo Work host. A builder without contributions, or whose process composes no store
    /// and contributes only signals, gets no Corfedo Work host.
    /// </summary>
    public static void ApplyAdapters(IHostApplicationBuilder builder, CompositionManifest manifest)
    {
        if (manifest.ContributorsTo<PlatformWork>().Any())
        {
            var work = new PlatformWork
            {
                Services = builder.Services,
                Configuration = builder.Configuration,
                HasStore = manifest.Composes<DurableWork>(),
                Events = Corfedo.Generated.Subscriptions.Create()
            };
            builder.ApplyContributions(work);
            work.AddHost();
        }
    }
}
