using System.Text.Json.Nodes;
using Corfedo.Contracts.Integrations;
using Corfedo.Features.Integrations.Slack;
using Corfedo.Testing.Slack;

namespace Corfedo.Features.Tests.Integrations;

[Trait("Category", "Unit")]
public sealed class SlackRequestsTests
{
    [Fact]
    public void Direct_messages_from_people_and_mentions_are_questions_and_edits_bot_messages_and_other_events_are_not()
    {
        var edit = SlackPayloads.MessageIm("D0ADA", "U0ADA", "edited", "2.0");
        edit["subtype"] = "message_changed";
        var bot = SlackPayloads.MessageIm("D0ADA", "U0BOT", "an answer", "3.0");
        bot["bot_id"] = "B0BOT";
        var channelMessage = SlackPayloads.MessageIm("C0GEN", "U0ADA", "hello", "4.0");
        channelMessage["channel_type"] = "channel";
        var threadStarted = new JsonObject
        {
            ["type"] = "assistant_thread_started", ["assistant_thread"] = new JsonObject { ["user_id"] = "U0ADA", ["channel_id"] = "D0ADA", ["thread_ts"] = "5.0" }
        };

        Assert.Equal(IntegrationQuestionSource.DirectMessage, Question(SlackPayloads.MessageIm("D0ADA", "U0ADA", "Where?", "1.0")));
        Assert.Equal(IntegrationQuestionSource.ChannelMention, Question(SlackPayloads.AppMention("C0GEN", "U0ADA", "<@U0BOT> where?", "1.0")));
        Assert.Null(Question(edit));
        Assert.Null(Question(bot));
        Assert.Null(Question(channelMessage));
        Assert.Null(Question(threadStarted));
        Assert.Null(Question(SlackPayloads.AppHomeOpened("U0ADA", "D0ADA", "messages")));
        Assert.Null(Question(SlackPayloads.AgentSessionStopped("D0ADA", "1.0", "U0ADA")));
    }

    [Fact]
    public void Block_actions_and_slash_commands_are_not_questions()
    {
        Assert.Null(SlackRequests.Interaction(SlackPayloads.BlockActions("A0ONE", "T0ACME", "U0ADA", "trigger-1", "D0ADA", "2.0", "1.0", "feedback", "helpful"))!
            .Question);
        Assert.Null(SlackRequests.Command(SlackPayloads.SlashCommand("A0ONE", "T0ACME", "C0GEN", "U0ADA", "/corfedo", "where is auth?", "trigger-2"))!.Question);
    }

    // The question of an event callback as ingress records it.
    private static IntegrationQuestionSource? Question(JsonObject @event)
    {
        var request = SlackRequests.Callback(SlackPayloads.EventCallback("A0ONE", "T0ACME", "Ev0001", @event));
        Assert.Equal(IntegrationInboundKind.Event, request!.Kind);
        return request.Question;
    }
}
