using System.Net;
using System.Text.Json.Nodes;
using Corfedo.Ai.Execution.Loop;
using Corfedo.Ai.Execution.Providers.ChatCompletions;
using Corfedo.Ai.Execution.Writing;
using Corfedo.Ai.Providers;
using Corfedo.Data.Entities.Ai;
using Microsoft.Extensions.AI;
using Corfedo.Ai.Providers.Catalog;

namespace Corfedo.Ai.Tests.Execution.Providers.ChatCompletions;

[Trait("Category", "Unit")]
public sealed class ChatCompletionsModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly AgentModelFacts Facts = new() { ContextWindow = 128_000, MaximumOutputTokens = 8192 };
    private const string Details =
        """[{"type":"reasoning.text","text":"Find the builder.","signature":"sig-1","index":0},{"type":"reasoning.encrypted","data":"enc-1","index":1}]""";

    [Fact]
    public async Task DeepSeek_reasoning_content_is_one_part_before_the_answer_and_returns_on_the_assistant_message()
    {
        var exchange = new ProviderExchange().Events(ProviderStreams.ChatCompletions(reasoning: ProviderStreams.DeepSeekReasoning))
            .Events(ProviderStreams.ChatCompletions());
        var model = Model(exchange, AiProviderKind.DeepSeek);
        var response = await model.StreamAsync([new(ChatRole.User, "Where?")], new() { MaxOutputTokens = 1000 }, _ => ValueTask.CompletedTask, Ct);
        Assert.Collection(response.Parts,
            part => Assert.Equal("Find the builder.", Assert.IsType<AgentReasoningPart>(part).Continuation),
            part => Assert.Equal("Looking.", Assert.IsType<AgentTextPart>(part).Text),
            part => Assert.Equal("search_code", Assert.IsType<AgentToolCallPart>(part).Name));
        Assert.Equal(new AgentUsage { InputTokens = 100, OutputTokens = 30, CacheReadTokens = 40, ReasoningTokens = 10 }, response.Usage);
        Assert.Equal(AiProviderKind.DeepSeek, model.Reasoning!.Provider);

        await model.StreamAsync(Replay("Find the builder."), new() { MaxOutputTokens = 1000 }, _ => ValueTask.CompletedTask, Ct);
        var assistant = Assistant(exchange.Requests[1].Json);
        Assert.Equal("Find the builder.", (string?)assistant["reasoning_content"]);
        Assert.Equal("Looking.", (string?)assistant["content"]);
    }

    // Detail chunks sharing an index concatenate their text; the cost reported in the usage is the call's cost.
    [Fact]
    public async Task OpenRouter_reasoning_details_are_assembled_by_index_and_returned_unchanged_with_the_reported_cost()
    {
        var exchange = new ProviderExchange().Events(ProviderStreams.ChatCompletions(reasoning: ProviderStreams.OpenRouterReasoning))
            .Events(ProviderStreams.ChatCompletions());
        var model = Model(exchange, AiProviderKind.OpenRouter);
        var response = await model.StreamAsync([new(ChatRole.User, "Where?")], new() { MaxOutputTokens = 1000 }, _ => ValueTask.CompletedTask, Ct);
        var reasoning = Assert.IsType<AgentReasoningPart>(response.Parts[0]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Details), JsonNode.Parse(reasoning.Continuation)));
        Assert.Equal([typeof(AgentReasoningPart), typeof(AgentTextPart), typeof(AgentToolCallPart)], response.Parts.Select(x => x.GetType()));
        Assert.Equal(0.00042m, response.ReportedCost);

        await model.StreamAsync(Replay(reasoning.Continuation), new() { MaxOutputTokens = 1000 }, _ => ValueTask.CompletedTask, Ct);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(reasoning.Continuation), Assistant(exchange.Requests[1].Json)["reasoning_details"]));
    }

    [Fact]
    public async Task A_compatible_endpoint_keeps_no_reasoning_and_is_sent_none()
    {
        var exchange = new ProviderExchange().Events(ProviderStreams.ChatCompletions(reasoning: new { reasoning_content = "Hidden." }));
        var model = Model(exchange, AiProviderKind.OpenAiCompatible);
        var response = await model.StreamAsync([new(ChatRole.User, "Where?")], new() { MaxOutputTokens = 1000 }, _ => ValueTask.CompletedTask, Ct);
        Assert.Null(model.Reasoning);
        Assert.Equal([typeof(AgentTextPart), typeof(AgentToolCallPart)], response.Parts.Select(x => x.GetType()));
        Assert.Null(response.ReportedCost);
        var body = Assert.Single(exchange.Requests).Body;
        Assert.DoesNotContain("reasoning", body, StringComparison.Ordinal);
        Assert.True(JsonNode.Parse(body)!["stream"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Rejected_credentials_are_deterministic_and_rate_limits_are_transient_after_retries()
    {
        var unauthorized = new ProviderExchange().Status(HttpStatusCode.Unauthorized);
        var failure = await Assert.ThrowsAsync<AgentModelException>(() =>
            Model(unauthorized, AiProviderKind.OpenRouter).StreamAsync([new(ChatRole.User, "Where?")], new(), _ => ValueTask.CompletedTask, Ct));
        Assert.Equal(("provider_authentication", false), (failure.Category, failure.Transient));
        var limited = new ProviderExchange().Status(HttpStatusCode.TooManyRequests, count: 4);
        failure = await Assert.ThrowsAsync<AgentModelException>(() =>
            Model(limited, AiProviderKind.DeepSeek).StreamAsync([new(ChatRole.User, "Where?")], new(), _ => ValueTask.CompletedTask, Ct));
        Assert.Equal(("provider_rate_limited", true), (failure.Category, failure.Transient));
        Assert.Equal(4, limited.Requests.Count);
    }

    private static ChatCompletionsModel Model(ProviderExchange exchange, AiProviderKind kind) =>
        new(new HttpClient(exchange), kind, "https://llm.example.test/v1", ProviderServices.Of(kind).Dialect, "model-test", Facts);

    private static ChatMessage[] Replay(string reasoning) =>
    [
        new(ChatRole.System, "You are Corfedo."), new(ChatRole.User, "Where?"),
        new(ChatRole.Assistant, [new AgentReasoningContent(reasoning), new TextContent("Looking."),
            new FunctionCallContent("call-1", "search_code", new Dictionary<string, object?> { ["query"] = "index" })]),
        new(ChatRole.Tool, [new FunctionResultContent("call-1", "found")])
    ];

    private static JsonNode Assistant(JsonNode body) => body["messages"]!.AsArray().Single(x => (string?)x!["role"] == "assistant")!;
}
