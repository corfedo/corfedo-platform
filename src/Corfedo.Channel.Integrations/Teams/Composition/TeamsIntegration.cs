using Corfedo.Channel.Integrations.Providers;
using Corfedo.Channel.Integrations.Runs.Composition;
using Corfedo.Channel.Integrations.Teams.Credentials;
using Corfedo.Channel.Integrations.Teams.Inbound;
using Corfedo.Features.Integrations.Teams.Composition;
using Corfedo.Runtime.Snapshots.Composition;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Integrations.Teams.Composition;

/// <summary>
/// Teams' processing of recorded activities, its private replies, link prompts and lifecycle within <see cref="IntegrationsInbound"/>, selected
/// by provider through <see cref="TeamsIntegrationProvider"/>, over a snapshot store of the apps' credentials and their Bot Connector tokens.
/// </summary>
public sealed class TeamsIntegration : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<IntegrationsInbound>().Requires<TeamsEntra>().Requires<Features.Integrations.Teams.Composition.TeamsConnector>();
        component.Services(services => services.AddSingleton<TeamsAppTokens>().AddScoped<TeamsInbound>().AddScoped<TeamsReplies>()
            .AddScoped<TeamsLinkPrompts>().AddScoped<TeamsLifecycle>().AddSingleton<IIntegrationProvider, TeamsIntegrationProvider>());
        SnapshotStores.Add<Guid, TeamsAppCredential, TeamsAppCredentialSource>(component);
    }
}
