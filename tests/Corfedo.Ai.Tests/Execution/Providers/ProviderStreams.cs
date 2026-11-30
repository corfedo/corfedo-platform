namespace Corfedo.Ai.Tests.Execution.Providers;

/// <summary>
/// Canned streamed responses in each provider's wire format: a step with reasoning, the text "Looking." and a <c>search_code</c> call, or
/// an answer "Done." without reasoning or calls.
/// </summary>
internal static class ProviderStreams
{
    public static (string?, object)[] Anthropic(bool answer = false)
    {
        var start = ("message_start", (object)new
        {
            type = "message_start",
            message = new
            {
                id = "msg_1", type = "message", role = "assistant", model = "claude-test", content = Array.Empty<object>(), stop_reason = (string?)null,
                stop_sequence = (string?)null,
                usage = new { input_tokens = 100, output_tokens = 1, cache_read_input_tokens = 50, cache_creation_input_tokens = 20 }
            }
        });
        (string?, object)[] Text(int index, params string[] deltas) =>
        [
            ("content_block_start", new { type = "content_block_start", index, content_block = new { type = "text", text = "" } }),
            .. deltas.Select(text => ((string?)"content_block_delta", (object)new { type = "content_block_delta", index, delta = new { type = "text_delta", text } })),
            ("content_block_stop", new { type = "content_block_stop", index })
        ];
        (string?, object) End(string reason) =>
            ("message_delta", new { type = "message_delta", delta = new { stop_reason = reason, stop_sequence = (string?)null }, usage = new { output_tokens = 30 } });
        if (answer) return [start, .. Text(0, "Done."), End("end_turn"), ("message_stop", new { type = "message_stop" })];
        return
        [
            start,
            ("content_block_start", new { type = "content_block_start", index = 0, content_block = new { type = "thinking", thinking = "", signature = "" } }),
            ("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "thinking_delta", thinking = "Find the " } }),
            ("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "thinking_delta", thinking = "builder." } }),
            ("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "signature_delta", signature = "sig-1" } }),
            ("content_block_stop", new { type = "content_block_stop", index = 0 }),
            .. Text(1, "Look", "ing."),
            ("content_block_start", new
            {
                type = "content_block_start", index = 2, content_block = new { type = "tool_use", id = "toolu_1", name = "search_code", input = new { } }
            }),
            ("content_block_delta", new { type = "content_block_delta", index = 2, delta = new { type = "input_json_delta", partial_json = """{"query":""" } }),
            ("content_block_delta", new { type = "content_block_delta", index = 2, delta = new { type = "input_json_delta", partial_json = "\"index\"}" } }),
            ("content_block_stop", new { type = "content_block_stop", index = 2 }),
            End("tool_use"),
            ("message_stop", new { type = "message_stop" })
        ];
    }

    public static (string?, object)[] Responses(bool answer = false)
    {
        var reasoning = new { type = "reasoning", id = "rs_1", summary = Array.Empty<object>(), encrypted_content = "enc-1" };
        var message = new
        {
            type = "message", id = "msg_1", role = "assistant", status = "completed",
            content = new object[] { new { type = "output_text", text = answer ? "Done." : "Looking.", annotations = Array.Empty<object>() } }
        };
        var call = new { type = "function_call", id = "fc_1", call_id = "call_1", name = "search_code", arguments = """{"query":"index"}""", status = "completed" };
        object Envelope(string status, object[] output, object? usage = null) => new
        {
            id = "resp_1", @object = "response", created_at = 1_760_000_000, status, model = "gpt-test", output, usage, store = false,
            parallel_tool_calls = true, tools = Array.Empty<object>(), tool_choice = "auto"
        };
        object[] output = answer ? [message] : [reasoning, message, call];
        var sequence = 0;
        List<(string?, object)> events = [("response.created", new { type = "response.created", sequence_number = sequence++, response = Envelope("in_progress", []) })];
        for (var index = 0; index < output.Length; index++)
        {
            events.Add(("response.output_item.added", new { type = "response.output_item.added", sequence_number = sequence++, output_index = index, item = output[index] }));
            if (output[index] == (object)message)
                events.Add(("response.output_text.delta", new
                {
                    type = "response.output_text.delta", sequence_number = sequence++, item_id = "msg_1", output_index = index, content_index = 0,
                    delta = answer ? "Done." : "Looking."
                }));
            events.Add(("response.output_item.done", new { type = "response.output_item.done", sequence_number = sequence++, output_index = index, item = output[index] }));
        }
        events.Add(("response.completed", new
        {
            type = "response.completed", sequence_number = sequence,
            response = Envelope("completed", output, new
            {
                input_tokens = 100, input_tokens_details = new { cached_tokens = 50 }, output_tokens = 30,
                output_tokens_details = new { reasoning_tokens = 10 }, total_tokens = 130
            })
        }));
        return [.. events];
    }

    /// <summary>A Responses stream that ends incomplete at the output limit, or failed, after some text.</summary>
    public static (string?, object)[] ResponsesEnding(string status)
    {
        object Envelope(string state, object? details = null, object? usage = null) => new
        {
            id = "resp_1", @object = "response", created_at = 1_760_000_000, status = state, model = "gpt-test", output = Array.Empty<object>(), usage,
            store = false, parallel_tool_calls = true, tools = Array.Empty<object>(), tool_choice = "auto", incomplete_details = details,
            error = state == "failed" ? new { code = "server_error", message = "The server had an error." } : null
        };
        return
        [
            ("response.created", new { type = "response.created", sequence_number = 0, response = Envelope("in_progress") }),
            ("response.output_item.added", new
            {
                type = "response.output_item.added", sequence_number = 1, output_index = 0,
                item = new { type = "message", id = "msg_1", role = "assistant", status = "in_progress", content = Array.Empty<object>() }
            }),
            ("response.output_text.delta", new
            {
                type = "response.output_text.delta", sequence_number = 2, item_id = "msg_1", output_index = 0, content_index = 0, delta = "A long"
            }),
            ($"response.{status}", new
            {
                type = $"response.{status}", sequence_number = 3,
                response = status == "incomplete"
                    ? Envelope("incomplete", new { reason = "max_output_tokens" }, new
                    {
                        input_tokens = 100, input_tokens_details = new { cached_tokens = 0 }, output_tokens = 1000,
                        output_tokens_details = new { reasoning_tokens = 0 }, total_tokens = 1100
                    })
                    : Envelope("failed")
            })
        ];
    }

    /// <summary>Chat Completions chunks: the reasoning deltas given, then text, a call (unless an answer), the finish reason and usage with a cost.</summary>
    public static (string?, object)[] ChatCompletions(bool answer = false, params object[] reasoning)
    {
        object Chunk(object[] choices, object? usage = null) =>
            new { id = "chatcmpl-1", @object = "chat.completion.chunk", created = 1_760_000_000, model = "model-test", choices, usage };
        object Delta(object delta, string? finish = null) => new { index = 0, delta, finish_reason = finish };
        (string?, object)[] call = answer ? [] :
        [
            (null, Chunk([Delta(new
            {
                tool_calls = new object[] { new { index = 0, id = "call_1", type = "function", function = new { name = "search_code", arguments = """{"query":"index"}""" } } }
            })]))
        ];
        return
        [
            (null, Chunk([Delta(new { role = "assistant", content = "" })])),
            .. reasoning.Select(x => ((string?)null, Chunk([Delta(x)]))),
            (null, Chunk([Delta(new { content = answer ? "Done." : "Looking." })])),
            .. call,
            (null, Chunk([Delta(new { }, answer ? "stop" : "tool_calls")])),
            (null, Chunk([], new
            {
                prompt_tokens = 100, completion_tokens = 30, total_tokens = 130, prompt_cache_hit_tokens = 40,
                completion_tokens_details = new { reasoning_tokens = 10 }, cost = 0.00042m
            })),
            (null, "[DONE]")
        ];
    }

    /// <summary>
    /// Gemini streamGenerateContent chunks: the text in two chunks and (unless an answer) a <c>search_code</c> call carrying the thought
    /// signature, with the finish reason and usage on the last chunk.
    /// </summary>
    public static (string?, object)[] Gemini(bool answer = false)
    {
        object Chunk(object[] parts, string? finish = null) => new
        {
            candidates = new[] { new { content = new { role = "model", parts }, finishReason = finish, index = 0 } },
            usageMetadata = finish is null ? null : new { promptTokenCount = 100, cachedContentTokenCount = 50, candidatesTokenCount = 20, thoughtsTokenCount = 10, totalTokenCount = 130 },
            modelVersion = "gemini-test", responseId = "resp-1"
        };
        if (answer) return [(null, Chunk([new { text = "Done." }], "STOP"))];
        return
        [
            (null, Chunk([new { text = "Look" }])),
            (null, Chunk([new { text = "ing." }])),
            (null, Chunk([new { functionCall = new { name = "search_code", args = new { query = "index" } }, thoughtSignature = "sig-1" }], "STOP"))
        ];
    }

    public static readonly object[] DeepSeekReasoning = [new { reasoning_content = "Find the " }, new { reasoning_content = "builder." }];

    // OpenRouter sends empty content alongside reasoning.
    public static readonly object[] OpenRouterReasoning =
    [
        new { content = "", reasoning_details = new object[] { new { type = "reasoning.text", text = "Find the ", index = 0 } } },
        new { content = "", reasoning_details = new object[] { new { type = "reasoning.text", text = "builder.", signature = "sig-1", index = 0 } } },
        new { content = "", reasoning_details = new object[] { new { type = "reasoning.encrypted", data = "enc-1", index = 1 } } }
    ];
}
