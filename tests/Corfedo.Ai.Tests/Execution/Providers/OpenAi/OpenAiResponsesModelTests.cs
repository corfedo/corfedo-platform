using System.Net;
using Corfedo.Ai.Execution.Loop;
using Corfedo.Ai.Execution.Providers.OpenAi;
using Corfedo.Ai.Execution.Writing;
using Corfedo.Ai.Providers;
using Microsoft.Extensions.AI;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Tests.Execution.Providers.OpenAi;

[Trait("Category", "Unit")]
public sealed class OpenAiResponsesModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly AgentModelFacts Facts = new() { ContextWindow = 400_000, MaximumOutputTokens = 128_000 };
    private const string Reasoning = """{"id":"rs_1","encrypted_content":"enc-1"}""";

    [Fact]
    public async Task A_response_keeps_its_encrypted_reasoning_item_before_the_text_and_call()
    {
        var exchange = new ProviderExchange().Events(ProviderStreams.Responses());
        var response = await Model(exchange).StreamAsync([new(ChatRole.User, "Where?")], new() { MaxOutputTokens = 1000 }, _ => ValueTask.CompletedTask, Ct);

        Assert.Collection(response.Parts,
            part => Assert.Equal(Reasoning, Assert.IsType<AgentReasoningPart>(part).Continuation),
            part => Assert.Equal("Looking.", Assert.IsType<AgentTextPart>(part).Text),
            part => Assert.Equal(("search_code", """{"query":"index"}"""), (Assert.IsType<AgentToolCallPart>(part).Name, ((AgentToolCallPart)part).Arguments)));
        Assert.Equal(new AgentUsage { InputTokens = 100, OutputTokens = 30, CacheReadTokens = 50, ReasoningTokens = 10 }, response.Usage);
    }

    [Fact]
    public async Task A_request_is_not_stored_includes_encrypted_reasoning_and_replays_the_reasoning_item()
    {
        var exchange = new ProviderExchange().Events(ProviderStreams.Responses());
        var call = new FunctionCallContent("call-1", "search_code", new Dictionary<string, object?> { ["query"] = "index" });
        ChatMessage[] messages =
        [
            new(ChatRole.System, "You are Corfedo."), new(ChatRole.User, "Where?"),
            new(ChatRole.Assistant, [new AgentReasoningContent(Reasoning), new TextContent("Looking."), call]),
            new(ChatRole.Tool, [new FunctionResultContent("call-1", "found")])
        ];
        await Model(exchange).StreamAsync(messages, new() { MaxOutputTokens = 1000 }, _ => ValueTask.CompletedTask, Ct);

        var body = Assert.Single(exchange.Requests).Json;
        Assert.False((bool?)body["store"]);
        Assert.Contains("reasoning.encrypted_content", body["include"]!.AsArray().Select(x => (string?)x));
        var input = body["input"]!.AsArray();
        var reasoning = input.Single(x => (string?)x!["type"] == "reasoning")!;
        Assert.Equal(("rs_1", "enc-1"), ((string?)reasoning["id"], (string?)reasoning["encrypted_content"]));
        var order = input.Select(x => (string?)x!["type"] ?? (string?)x["role"]).ToList();
        Assert.True(order.IndexOf("reasoning") < order.IndexOf("function_call"));
        Assert.Equal("function_call_output", order[^1]);
    }

    // Without strict mode the provider accepts any schema; the backend validates the answer.
    [Fact]
    public async Task An_output_schema_is_sent_as_a_non_strict_json_schema_text_format()
    {
        var exchange = new ProviderExchange().Events(ProviderStreams.Responses(answer: true));
        var format = AgentRequests.ResponseFormat("""{"type":"object","properties":{"files":{"type":"array","items":{"type":"string"}}},"required":["files"]}""");
        await Model(exchange).StreamAsync([new(ChatRole.User, "Where?")], new() { MaxOutputTokens = 1000, ResponseFormat = format }, _ => ValueTask.CompletedTask, Ct);

        var text = Assert.Single(exchange.Requests).Json["text"]!["format"]!;
        Assert.Equal(("json_schema", "answer"), ((string?)text["type"], (string?)text["name"]));
        Assert.NotEqual(true, (bool?)text["strict"]);
        Assert.Equal(["files"], text["schema"]!["required"]!.AsArray().Select(x => (string?)x));
    }

    [Fact]
    public async Task Rejected_credentials_are_deterministic_and_server_errors_are_transient_after_retries()
    {
        var unauthorized = new ProviderExchange().Status(HttpStatusCode.Unauthorized);
        var failure = await Assert.ThrowsAsync<AgentModelException>(() => Call(unauthorized));
        Assert.Equal(("provider_authentication", false), (failure.Category, failure.Transient));
        Assert.Single(unauthorized.Requests);

        var unavailable = new ProviderExchange().Status(HttpStatusCode.InternalServerError, count: 4);
        failure = await Assert.ThrowsAsync<AgentModelException>(() => Call(unavailable));
        Assert.Equal(("provider_unavailable", true), (failure.Category, failure.Transient));
        Assert.Equal(4, unavailable.Requests.Count);
    }

    [Fact]
    public async Task An_incomplete_response_stops_at_its_length_and_a_failed_or_erroring_one_is_transient()
    {
        var incomplete = await Call(new ProviderExchange().Events(ProviderStreams.ResponsesEnding("incomplete")));
        Assert.Equal((ChatFinishReason.Length, 100L, 1000L), (incomplete.Finish, incomplete.Usage.InputTokens!.Value, incomplete.Usage.OutputTokens!.Value));
        var failure = await Assert.ThrowsAsync<AgentModelException>(() => Call(new ProviderExchange().Events(ProviderStreams.ResponsesEnding("failed"))));
        Assert.Equal(("provider_unavailable", true), (failure.Category, failure.Transient));
        failure = await Assert.ThrowsAsync<AgentModelException>(() => Call(new ProviderExchange().Events(
            ("error", new { type = "error", sequence_number = 0, code = "server_error", message = "The server had an error.", param = (string?)null }))));
        Assert.Equal(("provider_unavailable", true), (failure.Category, failure.Transient));
    }

    // The retry policy reports the failed attempts together.
    [Fact]
    public async Task Broken_connections_and_timeouts_are_transient_after_retries()
    {
        var broken = new ProviderExchange().Throw(() => new HttpRequestException("Connection reset."), count: 4);
        var failure = await Assert.ThrowsAsync<AgentModelException>(() => Call(broken));
        Assert.Equal(("provider_unavailable", true), (failure.Category, failure.Transient));
        Assert.Equal(4, broken.Requests.Count);
        var slow = new ProviderExchange().Throw(() => new TaskCanceledException("Timed out.", new TimeoutException()), count: 4);
        failure = await Assert.ThrowsAsync<AgentModelException>(() => Call(slow));
        Assert.Equal(("provider_unavailable", true), (failure.Category, failure.Transient));
    }

    private static Task<AgentModelResponse> Call(ProviderExchange exchange) =>
        Model(exchange).StreamAsync([new(ChatRole.User, "Where?")], new() { MaxOutputTokens = 1000 }, _ => ValueTask.CompletedTask, Ct);

    private static OpenAiResponsesModel Model(ProviderExchange exchange) => new(new HttpClient(exchange), AiProviderKind.OpenAi, "https://api.openai.test/v1", "gpt-test", Facts);
}
