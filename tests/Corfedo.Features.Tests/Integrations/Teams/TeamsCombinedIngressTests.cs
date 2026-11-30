using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Teams;
using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Features.Integrations.Teams.Composition;
using Corfedo.Runtime.Execution;
using Corfedo.Testing.Teams;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TeamsConnector = Corfedo.Features.Integrations.Teams.Client.TeamsConnector;
using TeamsConnectorComponent = Corfedo.Features.Integrations.Teams.Composition.TeamsConnector;
using TeamsEntra = Corfedo.Features.Integrations.Teams.Client.TeamsEntra;
using TeamsEntraComponent = Corfedo.Features.Integrations.Teams.Composition.TeamsEntra;

namespace Corfedo.Features.Tests.Integrations.Teams;

// The combined profile serves the Teams messaging endpoint beside the platform's own bearer authentication, and its Corfedo Work store sends the
// inbox's due signal.
[Trait("Category", "Integration")]
public sealed class TeamsCombinedIngressTests
{
    private const string Home = TeamsTestHost.Home;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_combined_profile_records_a_verified_activity_and_signals_it_through_its_store()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        await using var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway, profile: AccessTestHost.Combined, overrides: builder =>
        {
            builder.RouteHttpClient<WebhooksTeams, TeamsTokenVerifier>(teams.CreateHttpHandler);
            builder.RouteHttpClient<TeamsEntraComponent, TeamsEntra>(teams.CreateHttpHandler);
            builder.RouteHttpClient<TeamsConnectorComponent, TeamsConnector>(teams.CreateHttpHandler);
        });
        var due = new DueSignals();
        using var subscription = host.Services.GetRequiredService<IWorkSignals>().Subscribe(WorkTopics.Due, due);
        await host.StartAsync(Ct);
        await due.Listening.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var (appId, bot) = await TeamsTestHost.TenantAppAsync(host.Services.GetRequiredService<OperationInvoker>(), fixture, teams);
        var alex = teams.AddUser(Home, "Alex Tester");
        var activity = new TeamsActivities(teams, bot).InstallationUpdate(teams.AddPersonalChat(bot, alex), alex, "add");
        // The public listener behind the loopback proxy that asserts HTTPS, as a deployment's TLS-terminating proxy does.
        using var http = new HttpClient { BaseAddress = host.App.ListenerAddress(Uri.UriSchemeHttp, "127.0.0.1"), Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.Host = OAuthWorld.IssuerUri.Host;
        http.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");

        var delivery = await new TeamsIngressDriver(http, teams).SendAsync(new Uri(http.BaseAddress!, TeamsAddresses.MessagingPathPrefix + appId.ToString("N")),
            bot, activity, cancellationToken: Ct);

        Assert.Equal(200, delivery.Last.StatusCode);
        await using (var db = fixture.SystemDb())
            Assert.True(await db.IntegrationInboundRecords.AnyAsync(x => x.AppId == appId, Ct));
        await due.Inbound.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
    }

    private sealed class DueSignals : ISignalSubscriber
    {
        public TaskCompletionSource Listening { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Inbound { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Received(string key)
        {
            if (key == IntegrationInboundLeases.Name) Inbound.TrySetResult();
        }

        public void Resync() => Listening.TrySetResult();
    }
}
