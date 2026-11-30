using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Corfedo.Features.Integrations.Teams.Composition;

/// <summary>
/// The Bot Connector client of every Teams app, with refusals as <see cref="TeamsRefusal"/>. <c>Microsoft.Teams</c> logs request bodies, which hold
/// answer text, at <c>Trace</c> and <c>Debug</c>, so its categories log from <see cref="LogLevel.Information"/>.
/// </summary>
public sealed class TeamsConnector : IComponent
{
    public void Compose(IComponentBuilder component) => component.Services(services =>
    {
        services.AddTransient<TeamsRefusals>();
        services.AddHttpClient<Client.TeamsConnector>(client => client.Timeout = TeamsHttp.Timeout).ConfigurePrimaryHttpMessageHandler(TeamsHttp.Handler)
            .AddHttpMessageHandler<TeamsRefusals>();
        services.Configure<LoggerFilterOptions>(options => options.Rules.Add(new LoggerFilterRule(null, "Microsoft.Teams", LogLevel.Information, null)));
    });
}
