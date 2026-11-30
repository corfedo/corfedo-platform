using System.Text.Json.Nodes;
using Corfedo.Testing.Slack;
using Newtonsoft.Json;
using SlackNet.Blocks;
using SlackNet.Events;
using SlackNet.Interaction;
using SlackNet.SocketMode;

namespace Corfedo.Features.Tests.Integrations.Slack.Client;

// SlackNet 0.19.0's payload models read the documented shapes; which fields Corfedo needs and which are dropped.
[Trait("Category", "Unit")]
public sealed class SlackNetPayloadTests
{
    [Fact]
    public void Event_callbacks_keep_routing_and_deduplication_fields()
    {
        var callback = Read<EventCallback>(SlackPayloads.EventCallback("A1", "T1", "Ev1", SlackPayloads.MessageIm("D1", "U1", "hello", "1.2", "1.1")));
        Assert.Equal(("A1", "T1", "Ev1", "ECEv1"), (callback.ApiAppId, callback.TeamId, callback.EventId, callback.EventContext));
        Assert.Equal(("T1", "UBOT", true), (callback.Authorizations[0].TeamId, callback.Authorizations[0].UserId, callback.Authorizations[0].IsBot));
        var message = Assert.IsType<MessageEvent>(callback.Event);
        Assert.Equal(("D1", "U1", "hello", "1.2", "1.1", "im"), (message.Channel, message.User, message.Text, message.Ts, message.ThreadTs, message.ChannelType));

        var mention = Assert.IsType<AppMention>(Read<EventCallback>(SlackPayloads.EventCallback("A1", "T1", "Ev2", SlackPayloads.AppMention("C1", "U1", "hi", "3.3", "1.1"))).Event);
        Assert.Equal(("C1", "1.1"), (mention.Channel, mention.ThreadTs));

        // Not modelled: context_team_id and context_enterprise_id on the callback, is_enterprise_install in authorizations.
        var json = JsonConvert.SerializeObject(callback, SlackNetFixture.Json.SerializerSettings);
        Assert.DoesNotContain("context_team_id", json);
        Assert.DoesNotContain("is_enterprise_install", json);
    }

    [Fact]
    public void Event_time_in_microseconds_reads_as_zero()
    {
        // The app_mention reference shows event_time 1515449483000108; SlackNet's int field drops it without failing the payload.
        var payload = SlackPayloads.EventCallback("A1", "T1", "Ev3", SlackPayloads.AppMention("C1", "U1", "hi", "3.3"), eventTime: 1515449483000108);
        var callback = Read<EventCallback>(payload);
        Assert.Equal((0, "Ev3"), (callback.EventTime, callback.EventId));
        Assert.IsType<AppMention>(callback.Event);
    }

    [Fact]
    public void Agent_and_lifecycle_events_are_read()
    {
        var stopped = Assert.IsType<AgentSessionStopped>(Event(SlackPayloads.AgentSessionStopped("D1", "1.1", "U1", "2.2")));
        Assert.Equal(("D1", "1.1", "U1", "2.2"), (stopped.Channel, stopped.ThreadTs, stopped.User, stopped.StreamingMessageTs.Single()));

        var context = Assert.IsType<AppContextChanged>(Event(SlackPayloads.AppContextChanged("C9", "T1")));
        Assert.Equal(("slack#/types/channel_id", "C9"), (context.Context.Entities[0].Type, context.Context.Entities[0].Value.ToString()));
        Assert.Equal(AppHomeTab.Messages, Assert.IsType<AppHomeOpened>(Event(SlackPayloads.AppHomeOpened("U1", "D1", "messages"))).Tab);
        Assert.Equal(["UBOT"], Assert.IsType<TokensRevoked>(Event(SlackPayloads.TokensRevoked(["UBOT"], ["U1"]))).Tokens["bot"]);
        Assert.IsType<AppUninstalled>(Event(SlackPayloads.AppUninstalled()));
        Assert.Equal("challenge-1", Read<UrlVerification>(SlackPayloads.UrlVerification("challenge-1")).Challenge);
    }

    [Fact]
    public void Block_actions_and_slash_commands_keep_the_trigger_and_location()
    {
        var actions = Assert.IsType<BlockActionRequest>(Read<InteractionRequest>(SlackPayloads.BlockActions("A1", "T1", "U1", "trigger-1", "D1", "2.2", "1.1", "feedback_good", "run-1")));
        Assert.Equal(("A1", "T1", "U1", "trigger-1"), (actions.ApiAppId, actions.Team.Id, actions.User.Id, actions.TriggerId));
        Assert.Equal(("D1", "2.2", "1.1"), (actions.Container.ChannelId, actions.Container.MessageTs, actions.Container.ThreadTs));
        Assert.Equal(("feedback_good", "run-1", "feedback"), (actions.Action.ActionId, ((ButtonAction)actions.Action).Value, actions.Action.BlockId));
        Assert.False(actions.IsEnterpriseInstall);

        // Socket Mode delivers slash commands as JSON; is_enterprise_install is not modelled.
        var envelope = Read<SocketMessage>(new JsonObject
        {
            ["envelope_id"] = "e1", ["type"] = "slash_commands", ["accepts_response_payload"] = true,
            ["payload"] = SlackPayloads.SlashCommand("A1", "T1", "C1", "U1", "/corfedo", "find", "trigger-2")
        });
        var command = Assert.IsType<SlashCommandEnvelope>(envelope).Payload;
        Assert.Equal(("A1", "T1", "C1", "U1", "/corfedo", "find", "trigger-2"),
            (command.ApiAppId, command.TeamId, command.ChannelId, command.UserId, command.Command, command.Text, command.TriggerId));
        Assert.DoesNotContain("is_enterprise_install", JsonConvert.SerializeObject(command, SlackNetFixture.Json.SerializerSettings));
    }

    private static Event Event(JsonObject @event) => Read<EventCallback>(SlackPayloads.EventCallback("A1", "T1", "Ev", @event)).Event;

    private static T Read<T>(JsonObject payload) => JsonConvert.DeserializeObject<T>(payload.ToJsonString(), SlackNetFixture.Json.SerializerSettings)!;
}
