using System.Text.Json;
using System.Text.Json.Nodes;
using Corfedo.Ai.Execution.Loop;
using Corfedo.Ai.Execution.Providers.Anthropic;
using Corfedo.Ai.Execution.Providers.ChatCompletions;
using Corfedo.Ai.Execution.Providers.OpenAi;
using Corfedo.Ai.Providers;
using Corfedo.Ai.Tests.Execution.Providers;
using Corfedo.Data.Entities.Ai;
using Microsoft.Extensions.AI;
using Corfedo.Ai.Providers.Catalog;

namespace Corfedo.Ai.Tests.Execution.Loop;

/// <summary>
/// Request bodies of a run that replays an earlier run, per provider client: the run context and message form one user message, tool calls
/// pair with their results, and reasoning returns only to the endpoint and model that produced it.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ReplayRequestTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly AgentModelFacts Facts = new() { ContextWindow = 200_000, MaximumOutputTokens = 8192 };
    private static readonly Guid Search = Guid.NewGuid(), Listing = Guid.NewGuid();

    [Fact]
    public async Task Anthropic_replays_user_blocks_tool_pairs_and_its_own_thinking()
    {
        const string thinking = """{"type":"thinking","thinking":"Find the builder.","signature":"sig-1"}""";
        const string endpoint = "https://api.anthropic.test";
        foreach (var model in new[] { "claude-test", "claude-other" })
        {
            var exchange = new ProviderExchange().Events(ProviderStreams.Anthropic());
            var target = new AnthropicModel(new HttpClient(exchange), AiProviderKind.Anthropic, MessagesRoute.Anthropic, endpoint, model, Facts);
            await SendAsync(target, Transcript(AiProviderKind.Anthropic, endpoint, "claude-test", thinking));

            var messages = Assert.Single(exchange.Requests).Json["messages"]!.AsArray();
            Assert.Equal(["user", "assistant", "user", "assistant", "user", "assistant", "user"], messages.Select(x => (string?)x!["role"]));
            Assert.Equal(["text", "text"], Types(messages[0]!));
            Assert.Equal(model == "claude-test" ? ["thinking", "text", "tool_use"] : ["text", "tool_use"], Types(messages[1]!));
            Assert.Equal(["tool_result"], Types(messages[2]!));
            Assert.Equal((string?)messages[1]!["content"]!.AsArray()[^1]!["id"], (string?)messages[2]!["content"]![0]!["tool_use_id"]);
            // The client sends a call to a tool the request does not declare; replay leaves such calls out before projection.
            Assert.Equal("list_repositories", (string?)messages[3]!["content"]!.AsArray()[^1]!["name"]);
            Assert.Equal(["text", "text"], Types(messages[^1]!));
        }
    }

    [Fact]
    public async Task OpenAi_responses_replay_user_parts_call_items_and_its_own_reasoning()
    {
        const string reasoning = """{"id":"rs_1","encrypted_content":"enc-1"}""";
        const string endpoint = "https://api.openai.test/v1";
        foreach (var model in new[] { "gpt-test", "gpt-other" })
        {
            var exchange = new ProviderExchange().Events(ProviderStreams.Responses());
            var target = new OpenAiResponsesModel(new HttpClient(exchange), AiProviderKind.OpenAi, endpoint, model, Facts);
            await SendAsync(target, Transcript(AiProviderKind.OpenAi, endpoint, "gpt-test", reasoning));

            var input = Assert.Single(exchange.Requests).Json["input"]!.AsArray();
            List<string?> items = [.. input.Select(x => (string?)x!["role"] ?? (string?)x["type"])];
            Assert.Equal(model == "gpt-test"
                    ? ["system", "user", "reasoning", "assistant", "function_call", "function_call_output", "function_call", "function_call_output", "assistant", "user"]
                    : ["system", "user", "assistant", "function_call", "function_call_output", "function_call", "function_call_output", "assistant", "user"],
                items);
            Assert.Equal(2, input[1]!["content"]!.AsArray().Count);
            Assert.Equal(2, input[^1]!["content"]!.AsArray().Count);
            var calls = input.Where(x => (string?)x!["type"] == "function_call").Select(x => (string?)x!["call_id"]).ToArray();
            Assert.Equal(calls, input.Where(x => (string?)x!["type"] == "function_call_output").Select(x => (string?)x!["call_id"]));
        }
    }

    [Fact]
    public async Task Chat_completions_replay_user_parts_tool_messages_and_its_own_reasoning()
    {
        const string endpoint = "https://llm.example.test/v1";
        foreach (var model in new[] { "model-test", "model-other" })
        {
            var exchange = new ProviderExchange().Events(ProviderStreams.ChatCompletions());
            var target = new ChatCompletionsModel(new HttpClient(exchange), AiProviderKind.DeepSeek, endpoint, ChatCompletionsDialect.DeepSeek, model, Facts);
            await SendAsync(target, Transcript(AiProviderKind.DeepSeek, endpoint, "model-test", "Find the builder."));

            var messages = Assert.Single(exchange.Requests).Json["messages"]!.AsArray();
            Assert.Equal(["system", "user", "assistant", "tool", "assistant", "tool", "assistant", "user"], messages.Select(x => (string?)x!["role"]));
            Assert.Equal(2, messages[1]!["content"]!.AsArray().Count);
            Assert.Equal(model == "model-test" ? "Find the builder." : null, (string?)messages[2]!["reasoning_content"]);
            Assert.Equal((string?)messages[2]!["tool_calls"]![0]!["id"], (string?)messages[3]!["tool_call_id"]);
            Assert.Equal(2, messages[^1]!["content"]!.AsArray().Count);
        }
    }

    private static List<string?> Types(JsonNode message) => [.. message["content"]!.AsArray().Select(x => (string?)x!["type"])];

    private static Task<AgentModelResponse> SendAsync(AgentModel model, IReadOnlyList<AgentTranscriptEntry> transcript) =>
        model.StreamAsync(AgentRequests.Project("You are Corfedo.", transcript, model.Reasoning),
            new() { MaxOutputTokens = 1000, ToolMode = ChatToolMode.Auto, Tools = [Declaration("search_code")] }, _ => ValueTask.CompletedTask, Ct);

    // An earlier run replayed at step 0, two steps and an answer, then the new run's context and message.
    private static List<AgentTranscriptEntry> Transcript(AiProviderKind provider, string endpoint, string model, string reasoning) =>
    [
        new TranscriptRuntimeNote { Text = "<run_context><current_time>2026-10-23T10:00:00Z</current_time></run_context>" },
        new TranscriptUserInput { Text = "Where is the builder?" },
        new TranscriptReasoning { Provider = provider, Endpoint = endpoint, Model = model, Continuation = reasoning },
        new TranscriptAssistantText { Text = "Looking." },
        new TranscriptToolCall { ToolInvocationId = Search, ToolName = "search_code", Arguments = """{"query":"builder"}""" },
        new TranscriptToolResult { ToolInvocationId = Search, Content = "Result cleared to save context; it returned c1 forge.example/acme/a src/Builder.cs. Repeat the call to see it." },
        new TranscriptToolCall { ToolInvocationId = Listing, ToolName = "list_repositories", Arguments = "{}" },
        new TranscriptToolResult { ToolInvocationId = Listing, Content = "[]" },
        new TranscriptAssistantText { Text = "In [Builder.cs](cite:c1)." },
        new TranscriptRuntimeNote { Text = "<run_context><current_time>2026-10-23T10:05:00Z</current_time></run_context>" },
        new TranscriptUserInput { Text = "And its tests?" }
    ];

    private static AIFunctionDeclaration Declaration(string name) =>
        AIFunctionFactory.CreateDeclaration(name, "A tool.", JsonDocument.Parse("""{"type":"object","properties":{"query":{"type":"string"}}}""").RootElement);
}
