using System.Text;
using System.Text.Json.Nodes;
using Corfedo.Channel.Integrations.Inbound.Processing;
using IntegrationProviderKind = Corfedo.Contracts.Integrations.IntegrationProviderKind;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Teams;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Teams;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using IntegrationInboundKind = Corfedo.Contracts.Integrations.IntegrationInboundKind;

namespace Corfedo.Channel.Integrations.Tests.Teams;

/// <summary>
/// A Teams installation of a ready tenant app whose Entra application is registered in the fake's tenant with a client secret, which a tenant
/// envelope holds, and the activities its conversations send. It answers personal chats in threads unless <c>personalChatThreads</c> is false.
/// </summary>
internal sealed record TeamsSetup(IdentityFixture Fixture, TeamsFake Fake, TeamsBot Bot, TeamsActivities Activities, IntegrationInstallation Installation, Guid CredentialId)
{
    public const string Tenant = "6f0c3a41-0000-4000-8000-00000000000a", Secret = "secret";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<TeamsSetup> InstallAsync(IdentityFixture fixture, IntegrationHosts host, TeamsFake teams, Guid? profile,
        IntegrationChannelMode mode = IntegrationChannelMode.Off, IEnumerable<TeamsFakeConversation>? channels = null, bool personalChatThreads = true)
    {
        var bot = teams.RegisterBot(Tenant);
        teams.AddSecret(bot, Secret);
        var appId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await using var db = fixture.TenantDb();
        var secret = new SecretStorage(db, host.Services.GetRequiredService<SecretEncryption>())
            .AddTenant(fixture.Tenant, TeamsCredentials.Purpose(TeamsCredentialKind.Secret), Encoding.UTF8.GetBytes(Secret));
        db.IntegrationApps.Add(new IntegrationApp
        {
            AppId = appId, Provider = IntegrationProvider.Teams, TenantId = fixture.Tenant, Name = "Corfedo", State = IntegrationAppState.Ready, CreatedAt = now
        });
        db.TeamsApps.Add(new TeamsApp
        {
            AppId = appId, TenantId = fixture.Tenant, ApplicationId = Guid.Parse(bot.AppId), HomeTenantId = Guid.Parse(Tenant),
            CredentialKind = TeamsCredentialKind.Secret, CredentialSecretId = secret
        });
        var installation = new IntegrationInstallation
        {
            InstallationId = Guid.NewGuid(), TenantId = fixture.Tenant, Provider = IntegrationProvider.Teams, AppId = appId, ExternalWorkspaceId = Tenant,
            ExternalWorkspaceName = "Contoso", BotUserId = bot.BotId, ProfileId = profile, ChannelMode = mode,
            Channels = [.. (channels ?? []).Select(x => new InstallationChannel { Id = x.Id, Name = x.Name ?? "General" })],
            State = IntegrationInstallationState.Active, InstalledByActorId = fixture.Actor, InstalledAt = now
        };
        db.IntegrationInstallations.Add(installation);
        if (!personalChatThreads)
            db.TeamsInstallations.Add(new() { InstallationId = installation.InstallationId, TenantId = fixture.Tenant, PersonalChatThreads = false });
        await db.SaveChangesAsync(Ct);
        return new(fixture, teams, bot, new TeamsActivities(teams, bot), installation, secret);
    }

    /// <summary>The claims of the installation's tenant's at-most-once sends: the owner's ID and the send step.</summary>
    public async Task<List<(Guid OwnerId, string Step)>> SendClaimsAsync()
    {
        await using var db = Fixture.TenantDb();
        return [.. (await db.IntegrationSends.AsNoTracking().ToListAsync(Ct)).Select(x => (x.OwnerId, x.Step))];
    }

    /// <summary>
    /// An activity recorded as ingress records it, with the question a message asks, as the inbound lease source hands it to processing.
    /// </summary>
    public async Task<RecordedInboundRequest> ReceivedAsync(JsonObject activity)
    {
        var message = new RecordedInboundRequest
        {
            InboundId = Guid.NewGuid(), AppId = Installation.AppId, Provider = IntegrationProviderKind.Teams, Kind = IntegrationInboundKind.Activity,
            TenantId = Installation.TenantId, Payload = activity.ToJsonString()
        };
        var conversation = activity["conversation"]!;
        IntegrationQuestionSource? question = (string?)activity["type"] != "message" ? null
            : (string?)conversation["conversationType"] == "personal" || (string?)activity["channelData"]?["productContext"] == "COPILOT"
                ? IntegrationQuestionSource.DirectMessage : IntegrationQuestionSource.ChannelMention;
        await using var db = Fixture.SystemDb();
        db.IntegrationInboundRecords.Add(new()
        {
            InboundId = message.InboundId, AppId = Installation.AppId, Provider = IntegrationProvider.Teams,
            Kind = Corfedo.Data.Entities.Integrations.IntegrationInboundKind.Activity, DeduplicationKey = $"{conversation["id"]}|{activity["id"]}",
            TenantId = Installation.TenantId, InstallationId = Installation.InstallationId, Question = question, ReceivedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(Ct);
        return message;
    }
}
