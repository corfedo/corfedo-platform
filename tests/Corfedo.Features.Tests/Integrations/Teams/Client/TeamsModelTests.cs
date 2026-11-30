using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Corfedo.Testing.Teams;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Teams.Apps;
using Microsoft.Teams.Apps.Schema;
using Microsoft.Teams.Apps.Schema.Entities;
using Microsoft.Teams.Core.Schema;

namespace Corfedo.Features.Tests.Integrations.Teams.Client;

// Microsoft.Teams.Apps 2.2.1's activity and entity models against the shapes recorded in a live tenant.
[Trait("Category", "Integration")]
public sealed class TeamsModelTests
{
    private const string Tenant = "6f0c3a41-0000-4000-8000-00000000000a";

    [Fact]
    public async Task Inbound_messages_of_every_conversation_type_read_into_the_package_models()
    {
        await using var fake = await TeamsFake.StartAsync();
        var bot = fake.RegisterBot(Tenant, "Corfedo Lab");
        var alex = fake.AddUser(Tenant, "Alex Tester");
        var build = new TeamsActivities(fake, bot);
        var team = fake.AddTeam(bot, [alex], "Corfedo Lab team", "lab");
        static MessageActivity Read(JsonObject json) => MessageActivity.FromActivity(CoreActivity.FromJsonString(json.ToJsonString()));

        var personal = Read(build.PersonalMessage(fake.AddPersonalChat(bot, alex), alex, "hi"));
        var group = Read(build.GroupChatMention(fake.AddGroupChat(bot, [alex]), alex, "hi"));
        var root = build.ChannelMention(team.Channel("lab"), alex, "hi");
        var channel = Read(build.ChannelMention(team.Channel("lab"), alex, "again", rootId: (string)root["id"]!));
        var copilot = Read(build.CopilotMessage(fake.AddGroupChat(bot, [alex], copilot: true), alex, "hi"));

        Assert.Equal((ConversationTypes.Personal, Tenant, alex.AadObjectId, "hi"),
            (personal.Conversation!.ConversationType, personal.Conversation.TenantId, personal.From!.AadObjectId, personal.Text));
        Assert.Equal(131, personal.Conversation.Id!.Length);
        Assert.Equal((ConversationTypes.GroupChat, true, "<at>Corfedo Lab</at> hi", "hi"),
            (group.Conversation!.ConversationType, group.Conversation.IsGroup, group.Text, group.TextWithoutMentions));
        Assert.Equal(bot.BotId, Assert.IsType<MentionEntity>(Assert.Single(group.Entities!)).Mentioned!.Id);
        Assert.Equal((ConversationTypes.Channel, $"{team.Channel("lab").Id};messageid={root["id"]}", team.Channel("lab").Id, team.Id, (string)root["id"]!),
            (channel.Conversation!.ConversationType, channel.Conversation.Id, channel.ChannelData!.TeamsChannelId, channel.ChannelData.TeamsTeamId, channel.ChannelData.ReplyChain!.Id));
        Assert.Equal(72, channel.Conversation.Id!.Length);
        Assert.Null(channel.ReplyToId);
        // productContext has no property of its own; it stays in the channel data's extension properties, and the ProductInfo entity is typed.
        Assert.Equal(ConversationTypes.GroupChat, copilot.Conversation!.ConversationType);
        Assert.Equal("COPILOT", copilot.ChannelData!.Properties["productContext"]?.ToString());
        Assert.Equal("COPILOT", copilot.Entities!.OfType<ProductInfoEntity>().Single().Id);
    }

    [Fact]
    public async Task Lifecycle_activities_and_the_feedback_invoke_read_into_the_package_models()
    {
        await using var fake = await TeamsFake.StartAsync();
        var bot = fake.RegisterBot(Tenant, "Corfedo Lab");
        var alex = fake.AddUser(Tenant, "Alex Tester");
        var build = new TeamsActivities(fake, bot);
        var team = fake.AddTeam(bot, [alex], "Corfedo Lab team");
        var chat = fake.AddPersonalChat(bot, alex);
        static CoreActivity Core(JsonObject json) => CoreActivity.FromJsonString(json.ToJsonString());

        var removed = InstallUpdateActivity.FromActivity(Core(build.InstallationUpdate(chat, alex, "remove")));
        var upgraded = InstallUpdateActivity.FromActivity(Core(build.InstallationUpdate(chat, alex, "upgrade")));
        var added = ConversationUpdateActivity.FromActivity(Core(build.ConversationUpdate(team.General, alex, added: [bot.BotId])));
        var feedback = InvokeActivity.FromActivity(Core(build.FeedbackInvoke(chat, alex, "1795387102883", "like", "Helpful")));

        Assert.Equal((InstallUpdateActions.Remove, InstallUpdateActions.Upgrade), (removed.Action, upgraded.Action));
        Assert.Equal((bot.BotId, ConversationEventTypes.TeamMemberAdded, team.Id, "Corfedo Lab team"),
            (Assert.Single(added.MembersAdded!).Id, added.ChannelData!.EventType, added.ChannelData.Team!.Id, added.ChannelData.Team.Name));
        Assert.Equal((InvokeNames.MessageSubmitAction, "1795387102883"), (feedback.Name, feedback.ReplyToId));
        var value = feedback.Value!["actionValue"]!.Deserialize<MessageSubmitFeedbackValue>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(("feedback", "like", "Helpful"), ((string)feedback.Value["actionName"]!, value.Reaction, (string)JsonNode.Parse(value.Feedback!)!["feedbackText"]!));
    }

    [Fact]
    public void Outbound_mentions_plans_and_targeted_message_info_serialize_to_the_recorded_shapes()
    {
        var alex = new TeamsChannelAccount { Id = "29:1alex", Name = "Alex Tester" };
        var mention = JsonNode.Parse(new MessageActivityInput().WithText("answered").AddMention(alex).ToJson())!;
        // The plan entities are marked experimental (ExperimentalTeamsPlan) in 2.2.1.
#pragma warning disable ExperimentalTeamsPlan
        var plan = new MessageActivityInput { Type = "typing" };
        plan.AddEntity(new PlanInfoEntity
        {
            PlanType = PlanTypes.Start,
            Steps = [new PlanStep { Id = "s1", Version = 1, Title = "Search the code", Status = PlanStepStatuses.Active }]
        });
        var planJson = JsonNode.Parse(plan.ToJson())!;
        var complete = JsonNode.Parse(new MessageActivityInput().WithText("Done").AddEntity(new PlanInfoEntity { PlanType = PlanTypes.Complete }).ToJson())!;
#pragma warning restore ExperimentalTeamsPlan
        var targeted = JsonNode.Parse(new MessageActivityInput().WithText("Only you").WithTargetedMessageInfo("1772129782775").ToJson())!;

        Assert.Equal("<at>Alex Tester</at> answered", (string)mention["text"]!);
        var mentionEntity = mention["entities"]![0]!;
        Assert.Equal(("mention", "29:1alex", "<at>Alex Tester</at>"), ((string)mentionEntity["type"]!, (string)mentionEntity["mentioned"]!["id"]!, (string)mentionEntity["text"]!));
        var info = planJson["entities"]![0]!;
        Assert.Equal(("typing", "planInfo", "start"), ((string)planJson["type"]!, (string)info["type"]!, (string)info["planType"]!));
        Assert.Equal(("s1", 1, "Search the code", "active"), ((string)info["steps"]![0]!["id"]!, (int)info["steps"]![0]!["version"]!,
            (string)info["steps"]![0]!["title"]!, (string)info["steps"]![0]!["status"]!));
        Assert.Null(complete["entities"]![0]!["steps"]);
        Assert.Equal(("targetedMessageInfo", "1772129782775"), ((string)targeted["entities"]![0]!["type"]!, (string)targeted["entities"]![0]!["messageId"]!));
    }

    [Fact]
    public void Referencing_the_packages_registers_nothing_by_itself()
    {
        var assemblies = new[] { typeof(MessageActivityInput).Assembly, typeof(CoreActivity).Assembly, typeof(Microsoft.Identity.Web.TokenAcquisitionOptions).Assembly };

        foreach (var assembly in assemblies)
        {
            Assert.Empty(assembly.GetCustomAttributes<HostingStartupAttribute>());
            Assert.DoesNotContain(assembly.GetTypes().SelectMany(type => type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)),
                method => method.GetCustomAttribute<ModuleInitializerAttribute>() is not null);
        }
    }
}
