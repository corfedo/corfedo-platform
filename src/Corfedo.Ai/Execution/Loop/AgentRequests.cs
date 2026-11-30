using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Corfedo.Ai.Prompts;
using Corfedo.Ai.Execution.Writing;
using Corfedo.Data.Entities.Ai;
using Microsoft.Extensions.AI;

namespace Corfedo.Ai.Execution.Loop;

/// <summary>
/// Projects an instance's stored transcript to the messages of a provider request. The projection is deterministic, so the prefix stays
/// byte-stable: the frozen system prompt, then every entry of the current segment in order, except that a step's tool results follow the
/// order of its calls, as the loop sends them, whatever order they completed in. Consecutive runtime notes and user input form one user
/// message with a text block each. The current segment starts after the last segment marker, or with the first entry. A step's content
/// keeps its response order. Reasoning continuations are sent only to the provider endpoint and model that produced them. Tool call IDs are
/// the invocation IDs.
/// </summary>
internal static class AgentRequests
{
    /// <summary>The instruction appended to a final call, which runs without tools.</summary>
    public const string FinalCallNote =
        "<runtime_note>The model call budget of this run is exhausted. Answer now from what was gathered; no tools can run.</runtime_note>";

    /// <summary>The instruction appended to a repair call, with the errors of the answer before it.</summary>
    public static string RepairNote(IReadOnlyList<string> errors) => PromptXml.Write(new XElement("runtime_note",
        "Your answer does not conform to the output schema of this run: " + string.Join(" ", errors)
        + " Answer again with only the corrected JSON value; no tools can run."));

    /// <summary>
    /// A subagent's task as its first user message, after the subagent rules a fork of the root needs, since it keeps the main composition
    /// (whose system prompt holds no subagent rules).
    /// </summary>
    public static string DelegatedTask(string task, IReadOnlyList<string> rules) =>
        (rules.Count == 0 ? "" : PromptXml.Write(new XElement("subagent_rules", string.Join("\n", rules))) + "\n")
        + PromptXml.Write(new XElement("delegated_task", task));

    public const string ReturnArtifactRule =
        "Do not call return_artifact: write the file and name it and its version in your answer. The agent that delegated this task reviews the file and returns it.";
    public const string PlainTextRule = "Your answer goes to the agent that delegated this task: write it in Markdown, not as JSON.";

    /// <summary>The provider-native JSON Schema constraint of the root agent's answers.</summary>
    public static ChatResponseFormat ResponseFormat(string schema)
    {
        using var document = JsonDocument.Parse(schema);
        return ChatResponseFormat.ForJsonSchema(document.RootElement.Clone(), "answer");
    }

    /// <summary>The text of the last step when that step made no tool call: an answer that has not ended its instance.</summary>
    public static string? LastAnswer(IReadOnlyList<AgentTranscriptEntry> transcript)
    {
        var steps = transcript.Where(x => x.StepNumber > 0 && x is TranscriptAssistantText or TranscriptToolCall or TranscriptReasoning).ToArray();
        if (steps.Length == 0) return null;
        var last = steps.Max(x => x.StepNumber);
        var entries = steps.Where(x => x.StepNumber == last).ToArray();
        return entries.Any(x => x is TranscriptToolCall) ? null : string.Concat(entries.OfType<TranscriptAssistantText>().Select(x => x.Text));
    }

    // Characters of UTF-8 request content per estimated token.
    private const double BytesPerToken = 3.5;

    public static List<ChatMessage> Project(string systemPrompt, IReadOnlyList<AgentTranscriptEntry> transcript, AgentReasoningScope? reasoning)
    {
        List<ChatMessage> messages = [new(ChatRole.System, systemPrompt)];
        ChatMessage? assistant = null, results = null;
        var step = -1;
        var segment = transcript.Select((entry, index) => (entry, index)).LastOrDefault(x => x.entry is TranscriptSegmentStarted, (null!, -1)).index;
        foreach (var entry in transcript.Skip(segment + 1))
            switch (entry)
            {
                case TranscriptRuntimeNote note:
                    User(note.Text);
                    break;
                case TranscriptUserInput input:
                    User(input.Text);
                    break;
                case TranscriptAssistantText text:
                    Assistant(text.StepNumber).Contents.Add(new TextContent(text.Text));
                    break;
                case TranscriptReasoning continuation:
                    if (reasoning is not null && continuation.Provider == reasoning.Provider && continuation.Endpoint == reasoning.Endpoint
                        && continuation.Model == reasoning.Model)
                        Assistant(continuation.StepNumber).Contents.Add(new AgentReasoningContent(continuation.Continuation));
                    break;
                case TranscriptToolCall call:
                    Assistant(call.StepNumber).Contents.Add(Call(call.ToolInvocationId, call.ToolName, call.Arguments));
                    break;
                case TranscriptToolResult result:
                    if (results is null) Add(results = new ChatMessage(ChatRole.Tool, []));
                    results.Contents.Add(new FunctionResultContent(CallId(result.ToolInvocationId), result.Content));
                    break;
            }
        for (var index = 1; index < messages.Count; index++)
            if (messages[index].Role == ChatRole.Tool) InCallOrder(messages[index - 1], messages[index]);
        return messages;

        // Consecutive runtime notes and user input are blocks of one user message, such as the run context and the message it precedes.
        void User(string text)
        {
            if (messages[^1].Role == ChatRole.User) messages[^1].Contents.Add(new TextContent(text));
            else Add(new ChatMessage(ChatRole.User, text));
        }

        void Add(ChatMessage message)
        {
            messages.Add(message);
            (assistant, results) = (null, message.Role == ChatRole.Tool ? message : null);
        }

        ChatMessage Assistant(int stepNumber)
        {
            if (assistant is null || step != stepNumber)
            {
                Add(new ChatMessage(ChatRole.Assistant, []));
                assistant = messages[^1];
            }
            step = stepNumber;
            return assistant;
        }
    }

    /// <summary>
    /// The calls of the last step without a committed result, with their position in the step; read-only calls are repeated under their
    /// invocation IDs.
    /// </summary>
    public static IReadOnlyList<(TranscriptToolCall Call, int Ordinal)> Unanswered(IReadOnlyList<AgentTranscriptEntry> transcript)
    {
        var last = transcript.OfType<TranscriptToolCall>().Select(x => x.StepNumber).DefaultIfEmpty(-1).Max();
        var answered = transcript.OfType<TranscriptToolResult>().Select(x => x.ToolInvocationId).ToHashSet();
        return transcript.OfType<TranscriptToolCall>().Where(x => x.StepNumber == last).Select((call, ordinal) => (call, ordinal))
            .Where(x => !answered.Contains(x.call.ToolInvocationId)).ToArray();
    }

    /// <summary>Adds the results of the last step's calls to the request: to the step's results already projected, in call order.</summary>
    public static void AddResults(List<ChatMessage> history, IEnumerable<FunctionResultContent> results)
    {
        if (history[^1].Role != ChatRole.Tool) history.Add(new ChatMessage(ChatRole.Tool, []));
        foreach (var result in results) history[^1].Contents.Add(result);
        InCallOrder(history[^2], history[^1]);
    }

    private static void InCallOrder(ChatMessage assistant, ChatMessage results)
    {
        var order = assistant.Contents.OfType<FunctionCallContent>().Select((call, index) => (call.CallId, index)).ToDictionary(x => x.CallId, x => x.index);
        var sorted = results.Contents.OrderBy(x => x is FunctionResultContent result && order.TryGetValue(result.CallId, out var index) ? index : int.MaxValue)
            .ToArray();
        results.Contents.Clear();
        foreach (var content in sorted) results.Contents.Add(content);
    }

    /// <summary>Estimated input tokens of request content: its UTF-8 size divided by 3.5, rounded up.</summary>
    public static long EstimateTokens(IEnumerable<ChatMessage> messages, IEnumerable<AITool> tools)
    {
        long bytes = 0;
        foreach (var tool in tools.OfType<AIFunctionDeclaration>())
            bytes += Encoding.UTF8.GetByteCount(tool.Name) + Encoding.UTF8.GetByteCount(tool.Description) + Encoding.UTF8.GetByteCount(tool.JsonSchema.GetRawText());
        foreach (var content in messages.SelectMany(x => x.Contents))
            bytes += content switch
            {
                TextContent text => Encoding.UTF8.GetByteCount(text.Text),
                FunctionCallContent call => Encoding.UTF8.GetByteCount(call.Name) + Encoding.UTF8.GetByteCount(Arguments(call)),
                FunctionResultContent result => Encoding.UTF8.GetByteCount(result.Result?.ToString() ?? ""),
                AgentReasoningContent continuation => Encoding.UTF8.GetByteCount(continuation.Continuation),
                _ => 0
            };
        return (long)Math.Ceiling(bytes / BytesPerToken);
    }

    public static AIFunctionDeclaration Declaration(AiToolDefinition tool)
    {
        using var schema = JsonDocument.Parse(tool.ParametersSchema);
        return AIFunctionFactory.CreateDeclaration(tool.Name, tool.Description, schema.RootElement.Clone());
    }

    /// <summary>The request content of one step content block, as the projection builds it from the transcript.</summary>
    public static AIContent Content(AgentStepContent content) => content switch
    {
        AgentStepText text => new TextContent(text.Text),
        AgentStepReasoning reasoning => new AgentReasoningContent(reasoning.Continuation),
        AgentToolCallWrite call => Call(call.ToolInvocationId, call.Name, call.Arguments),
        _ => throw new InvalidOperationException($"Unknown step content {content.GetType().Name}.")
    };

    public static FunctionCallContent Call(Guid invocation, string name, string arguments) =>
        new(CallId(invocation), name, JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments));

    public static string Arguments(FunctionCallContent call) => JsonSerializer.Serialize(call.Arguments ?? new Dictionary<string, object?>());

    public static string CallId(Guid invocation) => invocation.ToString("N");
}
