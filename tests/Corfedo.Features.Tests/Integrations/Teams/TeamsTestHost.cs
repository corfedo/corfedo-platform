using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Entities.Ai;
using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Teams;
using Microsoft.Extensions.Hosting;
using TeamsConnectorComponent = Corfedo.Features.Integrations.Teams.Composition.TeamsConnector;
using TeamsEntraComponent = Corfedo.Features.Integrations.Teams.Composition.TeamsEntra;

namespace Corfedo.Features.Tests.Integrations.Teams;

/// <summary>A Gateway whose calls to Microsoft (Entra and the Bot Connector) reach the Teams fake, with the deployment apps of <paramref name="configuration"/>.</summary>
internal static class TeamsTestHost
{
    public const string Home = "6f0c3a41-0000-4000-8000-00000000000a", Customer = "6f0c3a41-0000-4000-8000-00000000000c",
        Other = "6f0c3a41-0000-4000-8000-00000000000d";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<IHost> StartAsync(IdentityFixture fixture, TeamsFake teams, Func<string, Dictionary<string, string?>>? configuration = null)
    {
        var files = new ProfileFiles();
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway, configuration: configuration?.Invoke(files.Directory) ?? [],
            files: files, overrides: builder =>
            {
                builder.RouteHttpClient<TeamsEntraComponent, TeamsEntra>(teams.CreateHttpHandler);
                builder.RouteHttpClient<TeamsConnectorComponent, TeamsConnector>(teams.CreateHttpHandler);
            });
        await host.StartAsync(Ct);
        return host;
    }

    public static TrustedInvocation Admin(IdentityFixture fixture) => Trusted(fixture.Authority);
    public static TrustedInvocation Trusted(InvocationAuthority caller) => new(AccessTransport.TestSender(), caller);

    /// <summary>A ready tenant app with a client secret, registered in the fake's home tenant.</summary>
    public static async Task<(Guid AppId, TeamsBot Bot)> TenantAppAsync(OperationInvoker gateway, IdentityFixture fixture, TeamsFake teams)
    {
        var bot = teams.RegisterBot(Home);
        teams.AddSecret(bot, "secret");
        var app = (await gateway.InvokeAsync(new CreateTeamsAppRequest { Name = "Corfedo" }, Admin(fixture), Ct)).App;
        var ready = (await gateway.InvokeAsync(new SetTeamsAppCredentialsRequest
        {
            AppId = app.Summary.AppId, ExpectedRevision = app.Summary.Revision, ApplicationId = Guid.Parse(bot.AppId), HomeTenantId = Guid.Parse(Home),
            ClientSecret = "secret"
        }, Admin(fixture), Ct)).App;
        Assert.Equal(TeamsAppStatus.Ready, ready.Summary.Status);
        return (app.Summary.AppId, bot);
    }

    /// <summary>A profile of <paramref name="tenant"/> that installations can start with.</summary>
    public static async Task<Guid> ProfileAsync(IdentityFixture fixture, Guid tenant)
    {
        var profile = Guid.NewGuid();
        await using var db = fixture.SystemDb();
        db.AgentProfiles.Add(new AgentProfile { ProfileId = profile, TenantId = tenant, Name = "Answers", CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(Ct);
        return profile;
    }

    public static TeamsBindingSettings BindingSettings(Guid profile, string name = "Contoso") =>
        new() { TenantName = name, ProfileId = profile, Selection = new() { Mode = IntegrationSelectionMode.All, RepositoryIds = [] } };
}
