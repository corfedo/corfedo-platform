using System.Net;
using System.Text.Json.Nodes;
using Corfedo.Contracts.Integrations;
using Corfedo.Features.Integrations.Teams;
using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Testing.Teams;

namespace Corfedo.Features.Tests.Integrations.Teams;

// What the messaging endpoint records of the activities a live tenant sent, and the Bot Connector token check against the Bot Framework metadata.
[Trait("Category", "Integration")]
public sealed class TeamsIngressTests
{
    private const string Home = TeamsTestHost.Home;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Questions_lifecycle_activities_and_other_activities_are_classified_with_their_conversation_key_and_tenant()
    {
        await using var fake = await TeamsFake.StartAsync();
        var bot = fake.RegisterBot(Home);
        var app = Guid.Parse(bot.AppId);
        var (alex, sam) = (fake.AddUser(Home, "Alex Tester"), fake.AddUser(Home, "Sam Tester"));
        var activities = new TeamsActivities(fake, bot);
        var personal = fake.AddPersonalChat(bot, alex);
        var group = fake.AddGroupChat(bot, [alex, sam]);
        var copilot = fake.AddGroupChat(bot, [alex], copilot: true);
        var team = fake.AddTeam(bot, [alex, sam], "Platform");
        var channel = team.General;

        TeamsActivityRecord? Classify(JsonObject activity) => TeamsIngress.Classify(activity, app);
        var question = Classify(activities.PersonalMessage(personal, alex, "hi"))!;
        Assert.Equal((true, IntegrationQuestionSource.DirectMessage, Home), (question.Record, question.Question, question.Tenant));
        Assert.StartsWith(personal.Id + "|", question.DeduplicationKey);
        Assert.Equal(IntegrationQuestionSource.DirectMessage, Classify(activities.CopilotMessage(copilot, alex, "hi"))!.Question);
        Assert.Equal(IntegrationQuestionSource.ChannelMention, Classify(activities.GroupChatMention(group, alex, "hi"))!.Question);
        Assert.Equal(IntegrationQuestionSource.ChannelMention, Classify(activities.ChannelMention(channel, alex, "hi"))!.Question);
        // A group chat message without the bot's mention asks nothing and is not recorded.
        var unmentioned = activities.GroupChatMention(group, alex, "hi");
        unmentioned.Remove("entities");
        Assert.False(Classify(unmentioned)!.Record);
        Assert.Equal((true, null), (Classify(activities.InstallationUpdate(team.General, alex, "add"))!.Record,
            Classify(activities.InstallationUpdate(team.General, alex, "add"))!.Question));
        Assert.True(Classify(activities.ConversationUpdate(group, alex, added: ["28:" + bot.AppId]))!.Record);
        // The feedback invoke is acknowledged without a record.
        Assert.False(Classify(activities.FeedbackInvoke(personal, alex, "1", "like", "Good"))!.Record);
        // The two tenant IDs of an activity must agree.
        var mismatched = activities.PersonalMessage(personal, alex, "hi");
        mismatched["channelData"]!["tenant"]!["id"] = TeamsTestHost.Customer;
        Assert.Null(Classify(mismatched));
        Assert.Null(Classify(new JsonObject { ["type"] = "message" }));
    }

    [Fact]
    public async Task Bot_connector_tokens_are_verified_for_the_app_the_endorsed_key_and_the_service_url()
    {
        await using var fake = await TeamsFake.StartAsync();
        var bot = fake.RegisterBot(Home);
        var user = fake.AddUser(Home, "Alex Tester");
        var activity = new TeamsActivities(fake, bot).PersonalMessage(fake.AddPersonalChat(bot, user), user, "hi");
        var verifier = new TeamsTokenVerifier(new Factory(fake));
        var verdicts = new List<bool>();
        var driver = new TeamsIngressDriver(new HttpClient(new Endpoint(async request =>
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!;
            verdicts.Add(await verifier.VerifyAsync(request.Headers.Authorization?.ToString(), bot.AppId, (string)body["serviceUrl"]!, Ct));
            return new HttpResponseMessage(HttpStatusCode.OK);
        })), fake);
        var url = new Uri("https://corfedo.example/webhooks/teams/1");

        foreach (var signing in new[]
        {
            TeamsSigning.Valid, new TeamsSigning { Offset = TimeSpan.FromHours(-2) }, new TeamsSigning { Audience = Guid.NewGuid().ToString() },
            new TeamsSigning { UnknownKey = true }, new TeamsSigning { UnendorsedKey = true }, new TeamsSigning { ServiceUrl = "https://elsewhere.example/" },
            new TeamsSigning { NoToken = true }, TeamsSigning.Valid
        })
            await driver.SendAsync(url, bot, activity, signing, Ct);

        Assert.Equal([true, false, false, false, false, false, false, true], verdicts);
    }

    private sealed class Factory(TeamsFake fake) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(fake.CreateHttpHandler());
    }

    private sealed class Endpoint(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }
}
