using System.Net;
using System.Text.Json;
using Corfedo.Ai.Execution.Loop;
using Corfedo.Ai.Execution.Providers.Anthropic;
using Corfedo.Ai.Execution.Writing;
using Corfedo.Ai.Providers;
using Corfedo.Ai.Providers.Catalog;
using Microsoft.Extensions.AI;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Tests.Execution.Providers.Anthropic;

[Trait("Category", "Unit")]
public sealed class AnthropicModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly AgentModelFacts Facts = new() { ContextWindow = 200_000, MaximumOutputTokens = 64_000 };
    private const string Thinking = """{"type":"thinking","thinking":"Find the builder.","signature":"sig-1"}""";

    [Fact]
    public async Task A_response_is_read_block_by_block_in_order_with_total_input_usage()
    {
        var exchange = new ProviderExchange().Events(ProviderStreams.Anthropic());
        var response = await Model(exchange).StreamAsync([new(ChatRole.User, "Where?")], new() { MaxOutputTokens = 1000 }, _ => ValueTask.CompletedTask, Ct);

        Assert.Collection(response.Parts,
            part => Assert.Equal(Thinking, Assert.IsType<AgentReasoningPart>(part).Continuation),
            part => Assert.Equal("Looking.", Assert.IsType<AgentTextPart>(part).Text),
            part => Assert.Equal(("search_code", """{"query":"index"}"""), (Assert.IsType<AgentToolCallPart>(part).Name, ((AgentToolCallPart)part).Arguments)));
        Assert.Equal(ChatFinishReason.ToolCalls, response.Finish);
        Assert.Equal(new AgentUsage { InputTokens = 170, OutputTokens = 30, CacheReadTokens = 50, CacheWriteTokens = 20 }, response.Usage);
        Assert.Null(response.ReportedCost);
    }

    // The answer's JSON Schema becomes the output format; constraints the API does not enforce move into descriptions.
    [Fact]
    public async Task An_output_schema_is_sent_as_the_json_schema_output_format()
    {
        var exchange = new ProviderExchange().Events(ProviderStreams.Anthropic());
        var format = AgentRequests.ResponseFormat("""{"type":"object","properties":{"files":{"type":"array","items":{"type":"string","minLength":1}}},"required":["files"]}""");
        await Model(exchange).StreamAsync([new(ChatRole.User, "Where?")], new() { MaxOutputTokens = 1000, ResponseFormat = format }, _ => ValueTask.CompletedTask, Ct);

        var output = Assert.Single(exchange.Requests).Json["output_config"]!["format"]!;
        Assert.Equal("json_schema", (string?)output["type"]);
        Assert.Equal(["files"], output["schema"]!["required"]!.AsArray().Select(x => (string?)x));
        Assert.Equal("string", (string?)output["schema"]!["properties"]!["files"]!["items"]!["type"]);
    }

    // Breakpoints: after the last tool, after the system prompt, on the latest message. Thinking returns unchanged before the text it preceded.
    [Fact]
    public async Task A_request_replays_thinking_in_order_and_marks_three_cache_breakpoints()
    {
        var exchange = new ProviderExchange().Events(ProviderStreams.Anthropic());
        var call = new FunctionCallContent("call-1", "search_code", new Dictionary<string, object?> { ["query"] = "index" });
        ChatMessage[] messages =
        [
            new(ChatRole.System, "You are Corfedo."), new(ChatRole.User, "Where?"),
            new(ChatRole.Assistant, [new AgentReasoningContent(Thinking), new TextContent("Looking."), call]),
            new(ChatRole.Tool, [new FunctionResultContent("call-1", "found")])
        ];
        ChatOptions options = new()
        {
            MaxOutputTokens = 1000, ToolMode = ChatToolMode.Auto,
            Tools = [Declaration("search_code"), Declaration("read_file")]
        };
        await Model(exchange).StreamAsync(messages, options, _ => ValueTask.CompletedTask, Ct);

        var body = Assert.Single(exchange.Requests).Json;
        var tools = body["tools"]!.AsArray();
        Assert.Null(tools[0]!["cache_control"]);
        Assert.Equal("ephemeral", (string?)tools[1]!["cache_control"]!["type"]);
        Assert.Equal("ephemeral", (string?)body["system"]!.AsArray()[^1]!["cache_control"]!["type"]);
        var sent = body["messages"]!.AsArray();
        Assert.Null(sent[0]!["content"]!.AsArray()[^1]!["cache_control"]);
        var assistant = sent[1]!["content"]!.AsArray();
        Assert.Equal(["thinking", "text", "tool_use"], assistant.Select(x => (string?)x!["type"]));
        Assert.Equal(("Find the builder.", "sig-1"), ((string?)assistant[0]!["thinking"], (string?)assistant[0]!["signature"]));
        Assert.Equal("ephemeral", (string?)sent[^1]!["content"]!.AsArray()[^1]!["cache_control"]!["type"]);
        Assert.Equal(1000, (int?)body["max_tokens"]);
        Assert.True((bool?)body["stream"]);
    }

    [Fact]
    public async Task Rejected_credentials_are_deterministic_and_overload_is_transient_after_retries()
    {
        var unauthorized = new ProviderExchange().Status(HttpStatusCode.Unauthorized);
        var failure = await Assert.ThrowsAsync<AgentModelException>(() => Call(unauthorized));
        Assert.Equal(("provider_authentication", false), (failure.Category, failure.Transient));
        Assert.Single(unauthorized.Requests);

        var overloaded = new ProviderExchange().Status((HttpStatusCode)529, count: 4);
        failure = await Assert.ThrowsAsync<AgentModelException>(() => Call(overloaded));
        Assert.Equal(("provider_unavailable", true), (failure.Category, failure.Transient));
        Assert.Equal(4, overloaded.Requests.Count);

        var limited = new ProviderExchange().Status(HttpStatusCode.TooManyRequests, count: 4);
        failure = await Assert.ThrowsAsync<AgentModelException>(() => Call(limited));
        Assert.Equal(("provider_rate_limited", true), (failure.Category, failure.Transient));
        Assert.Equal(4, limited.Requests.Count);

        var recovered = new ProviderExchange().Status(HttpStatusCode.ServiceUnavailable, count: 2).Events(ProviderStreams.Anthropic());
        await Call(recovered);
        Assert.Single(recovered.Requests.Select(x => x.Body).Distinct());
    }

    // A tool use cut off at the output limit.
    [Fact]
    public async Task Tool_input_that_is_not_a_json_object_becomes_a_call_without_arguments()
    {
        (string?, object)[] cut =
        [
            ProviderStreams.Anthropic()[0],
            ("content_block_start", new
            {
                type = "content_block_start", index = 0, content_block = new { type = "tool_use", id = "toolu_1", name = "search_code", input = new { } }
            }),
            ("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "input_json_delta", partial_json = """{"query":"ind""" } }),
            ("content_block_stop", new { type = "content_block_stop", index = 0 }),
            ("message_delta", new { type = "message_delta", delta = new { stop_reason = "max_tokens", stop_sequence = (string?)null }, usage = new { output_tokens = 30 } }),
            ("message_stop", new { type = "message_stop" })
        ];
        var response = await Call(new ProviderExchange().Events(cut));
        Assert.Equal(("search_code", "{}"), (Assert.IsType<AgentToolCallPart>(Assert.Single(response.Parts)).Name, ((AgentToolCallPart)response.Parts[0]).Arguments));
    }

    [Fact]
    public async Task Broken_connections_and_timeouts_are_transient_after_retries()
    {
        var broken = new ProviderExchange().Throw(() => new HttpRequestException("Connection reset."), count: 4);
        var failure = await Assert.ThrowsAsync<AgentModelException>(() => Call(broken));
        Assert.Equal(("provider_unavailable", true), (failure.Category, failure.Transient));
        var slow = new ProviderExchange().Throw(() => new TaskCanceledException("Timed out.", new TimeoutException()), count: 4);
        failure = await Assert.ThrowsAsync<AgentModelException>(() => Call(slow));
        Assert.Equal(("provider_unavailable", true), (failure.Category, failure.Transient));
    }

    // Vertex AI takes the model, version separator included, in the path and the API version in the body instead of the header.
    [Fact]
    public async Task Vertex_requests_name_the_model_in_the_path_and_the_version_in_the_body()
    {
        var exchange = new ProviderExchange().Events(ProviderStreams.Anthropic(answer: true));
        var model = new AnthropicModel(new HttpClient(exchange), AiProviderKind.Vertex, MessagesRoute.VertexRawPredict,
            "https://aiplatform.googleapis.com/v1/projects/my-project/locations/global/publishers/anthropic", "claude-sonnet-4-5@20250929", Facts);
        await model.StreamAsync([new(ChatRole.User, "Where?")], new() { MaxOutputTokens = 1000 }, _ => ValueTask.CompletedTask, Ct);

        var call = Assert.Single(exchange.Requests);
        Assert.Equal(("aiplatform.googleapis.com", "/v1/projects/my-project/locations/global/publishers/anthropic/models/claude-sonnet-4-5@20250929:streamRawPredict"),
            (call.Host, call.Path));
        Assert.Equal(("vertex-2023-10-16", true, null), (call.Json["anthropic_version"]!.GetValue<string>(), call.Json["stream"]!.GetValue<bool>(), call.Json["model"]));
        Assert.DoesNotContain("anthropic-version", call.Headers.Keys);
    }

    private static Task<AgentModelResponse> Call(ProviderExchange exchange) =>
        Model(exchange).StreamAsync([new(ChatRole.User, "Where?")], new() { MaxOutputTokens = 1000 }, _ => ValueTask.CompletedTask, Ct);

    private static AnthropicModel Model(ProviderExchange exchange) => new(new HttpClient(exchange), AiProviderKind.Anthropic, MessagesRoute.Anthropic, "https://api.anthropic.test", "claude-test", Facts);

    private static AIFunctionDeclaration Declaration(string name) =>
        AIFunctionFactory.CreateDeclaration(name, "A tool.", JsonDocument.Parse("""{"type":"object","properties":{"query":{"type":"string"}}}""").RootElement);
}
