using System.Text.RegularExpressions;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;

namespace Corfedo.Channel.Mcp.Tests.Ai;

/// <summary>
/// Corfedo AI over MCP with OAuth credentials, the operation transport in process (combined) or over gRPC (split), and an executor process
/// whose model answers by a script.
/// </summary>
[Trait("Category", "Integration")]
public sealed partial class McpAskTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [GeneratedRegex("conversation_id \"([0-9a-f-]{36})\"")]
    private static partial Regex Started();

    // ask returns the conversation at once; ask_output without block reports the run still working, and a blocking ask_output reports each
    // tool the run starts as progress and returns the answer with the conversation to follow up in.
    [Fact]
    public async Task Ask_returns_its_conversation_at_once_and_ask_output_waits_for_the_answer_with_progress()
    {
        await using var f = await McpAskFixture.CreateAsync(true);
        var connection = await f.AuthorizeAsync();
        using var client = McpHttp.Client(f.Mcp, connection.AccessToken);
        var tools = (await McpHttp.ResultAsync(await McpHttp.SendAsync(client, "tools/list", cancellationToken: Ct))).GetProperty("tools").EnumerateArray().ToArray();
        Assert.Equal(["ask", "ask_output", "ask_cancel"], tools[^3..].Select(x => x.GetProperty("name").GetString()));
        Assert.False(tools[^3].GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
        Assert.True(tools[^2].GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
        var cancel = tools[^1].GetProperty("annotations");
        Assert.Equal((false, true, true, false), (cancel.GetProperty("readOnlyHint").GetBoolean(), cancel.GetProperty("destructiveHint").GetBoolean(),
            cancel.GetProperty("idempotentHint").GetBoolean(), cancel.GetProperty("openWorldHint").GetBoolean()));

        var conversation = Guid.Parse(Started().Match(McpHttp.Text(await McpHttp.CallAsync(client, "ask", new { question = "List the repositories later" }))).Groups[1].Value);
        Assert.Matches(@"^Corfedo AI is still working in conversation .+ \(0 tool calls so far\)\. Call ask_output again",
            McpHttp.Text(await McpHttp.CallAsync(client, "ask_output", new { conversation_id = conversation, block = false })));

        await using var session = await McpSdkSession.CreateAsync(f.Mcp, connection.AccessToken);
        // The run goes on once ask_output has read it still working, so its wait reports the tool the run starts. A progress handler makes the
        // SDK send a progress token. Progress is checked on the reply as sent: the SDK client hands a notification that arrives just before the
        // result to the handler only sometimes (modelcontextprotocol/csharp-sdk#1991).
        var read = f.NextConversationReadAsync();
        var waiting = session.CallWithReplyAsync("ask_output", new { conversation_id = conversation }, new Progress<ProgressNotificationValue>());
        await read.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        f.Later.SetResult();
        var call = await waiting;
        Assert.Equal($"Listed 1 time.\n\nconversation_id: {conversation} (pass it to ask for a follow-up)\n", McpHttp.Text(call.Result));
        Assert.NotNull(call.ProgressToken);
        Assert.Equal(2, call.Messages.Length);
        var notified = call.Messages[0];
        Assert.Equal("notifications/progress", notified.GetProperty("method").GetString());
        var parameters = notified.GetProperty("params");
        Assert.Equal((call.ProgressToken, 1d, "1 tool call so far"), (parameters.GetProperty("progressToken").ToString(), parameters.GetProperty("progress").GetDouble(),
            parameters.GetProperty("message").GetString()));
        Assert.True(call.Messages[1].TryGetProperty("result", out _));

        // A follow-up continues the MCP conversation, which only MCP sees.
        Assert.Equal(conversation, Guid.Parse(Started().Match(McpHttp.Text(await McpHttp.CallAsync(client, "ask",
            new { question = "And then?", conversation_id = conversation }))).Groups[1].Value));
        Assert.StartsWith("Answer to And then?\n\n", McpHttp.Text(await McpHttp.CallAsync(client, "ask_output", new { conversation_id = conversation })));
        await using var db = f.TenantDb();
        var stored = await db.Conversations.SingleAsync(x => x.ConversationId == conversation, Ct);
        Assert.Equal((ConversationSource.Mcp, 2), (stored.Source, stored.MessageCount));
    }

    // The tools are offered only to connections that may invoke AI while Corfedo AI is on for MCP; a run in progress keeps its conversation
    // busy, a wait ends at its timeout with the run still working, and another conversation is not found.
    [Fact]
    public async Task Ask_is_offered_with_the_scope_and_switch_and_waits_end_at_their_timeout()
    {
        await using var f = await McpAskFixture.CreateAsync(remote: false);
        using var reader = McpHttp.Client(f.Mcp, (await f.AuthorizeAsync("corfedo:repositories:code:read offline_access")).AccessToken);
        using var client = McpHttp.Client(f.Mcp, (await f.AuthorizeAsync()).AccessToken);
        async Task<string[]> Listed(HttpClient caller) => [.. (await McpHttp.ResultAsync(await McpHttp.SendAsync(caller, "tools/list", cancellationToken: Ct)))
            .GetProperty("tools").EnumerateArray().Select(x => x.GetProperty("name").GetString()!)];
        Assert.DoesNotContain("ask", await Listed(reader));
        Assert.Equal("permission_denied", McpHttp.Failure(await McpHttp.CallAsync(reader, "ask", new { question = "Hello" })).Code);
        await f.SetMcpAgentAsync(false);
        Assert.DoesNotContain("ask", await Listed(client));
        Assert.Equal("permission_denied", McpHttp.Failure(await McpHttp.CallAsync(client, "ask", new { question = "Hello" })).Code);
        await f.SetMcpAgentAsync(true);
        Assert.Contains("ask_output", await Listed(client));

        var conversation = Guid.Parse(Started().Match(McpHttp.Text(await McpHttp.CallAsync(client, "ask", new { question = "Answer later" }))).Groups[1].Value);
        Assert.Matches("^Corfedo AI is still working", McpHttp.Text(await McpHttp.CallAsync(client, "ask_output", new { conversation_id = conversation, timeout = 1 })));
        Assert.Equal("conversation_busy", McpHttp.Failure(await McpHttp.CallAsync(client, "ask", new { question = "Again", conversation_id = conversation })).Code);
        Assert.Equal("not_found", McpHttp.Failure(await McpHttp.CallAsync(client, "ask_output", new { conversation_id = Guid.NewGuid() })).Code);
        var unknown = McpHttp.Failure(await McpHttp.CallAsync(client, "ask_output", new { conversation_id = conversation, wait = true }));
        Assert.Equal(("invalid_argument", true), (unknown.Code, unknown.Message.Contains("wait")));
        f.Later.SetResult();
        Assert.StartsWith("Answer to Answer later\n\n", McpHttp.Text(await McpHttp.CallAsync(client, "ask_output", new { conversation_id = conversation })));
    }

    // The server instructions guide the tools the connection is offered and name those it is not: Corfedo AI leads broad questions while
    // it is offered, a scope the connection was not granted withholds its tools, and the workspace's MCP switch withholds Corfedo AI with its
    // own sentence. initialize returns the same instructions as server/discover.
    [Fact]
    public async Task Server_instructions_follow_the_tools_of_the_connection()
    {
        await using var f = await McpAskFixture.CreateAsync(remote: false);
        var all = (await f.AuthorizeAsync("corfedo:ai:invoke corfedo:repositories:code:read corfedo:repositories:dependencies:read "
            + "corfedo:repositories:security:read offline_access")).AccessToken;
        using var full = McpHttp.Client(f.Mcp, all);
        using var reader = McpHttp.Client(f.Mcp, (await f.AuthorizeAsync("corfedo:repositories:code:read offline_access")).AccessToken);
        async Task<string> Discovered(HttpClient caller) =>
            (await McpHttp.ResultAsync(await McpHttp.SendAsync(caller, "server/discover", cancellationToken: Ct))).GetProperty("instructions").GetString()!;

        var offered = await Discovered(full);
        Assert.StartsWith("Corfedo searches and reads the repositories this workspace has indexed", offered);
        Assert.Contains("start with ask", offered);
        foreach (var tool in new[] { "search_code", "find_usages", "read_file", "list_tree", "list_dependencies", "find_package", "list_security_findings", "list_advisories" })
            Assert.Contains($"use {tool}", offered);
        Assert.Contains("pass the continuation its result ends with", offered);
        Assert.Contains(Corfedo.Tools.ToolCatalog.MaskedCredentials, offered);
        Assert.DoesNotContain("does not offer", offered);
        Assert.DoesNotContain("Cover a broad question yourself", offered);
        using (var handshake = McpHttp.Client(f.Mcp, all))
        {
            handshake.DefaultRequestHeaders.Remove("MCP-Protocol-Version");
            using var initialize = new HttpRequestMessage(HttpMethod.Post, "/mcp")
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"raw","version":"1.0.0"}}}""",
                    System.Text.Encoding.UTF8, "application/json")
            };
            Assert.Equal(offered, (await McpHttp.ResultAsync(await handshake.SendAsync(initialize, Ct))).GetProperty("instructions").GetString());
        }

        var codeOnly = await Discovered(reader);
        Assert.Contains("use search_code", codeOnly);
        Assert.DoesNotContain("use find_package", codeOnly);
        Assert.DoesNotContain("start with ask", codeOnly);
        Assert.Contains("Cover a broad question yourself", codeOnly);
        Assert.Contains("This connection does not offer these tools:\n- Dependencies: list_dependencies, find_package\n"
            + "- Security findings and advisories: list_security_findings, get_security_finding, list_advisories, get_advisory\n"
            + "- Corfedo AI: ask, ask_output, ask_cancel\nWhich tools a connection offers depends on the permissions chosen", codeOnly);
        Assert.DoesNotContain("This workspace does not offer Corfedo AI", codeOnly);

        await f.SetMcpAgentAsync(false);
        var off = await Discovered(full);
        Assert.DoesNotContain("start with ask", off);
        Assert.Contains("Cover a broad question yourself", off);
        Assert.DoesNotContain("does not offer these tools", off);
        Assert.EndsWith("\n\nThis workspace does not offer Corfedo AI (ask, ask_output, ask_cancel) to MCP clients.", off);
    }

    // ask_cancel cancels the conversation's run in progress, after which ask_output reports it cancelled and the conversation takes a
    // follow-up; once the run has ended nothing is running, and another conversation is not found.
    [Fact]
    public async Task Ask_cancel_cancels_the_run_in_progress()
    {
        await using var f = await McpAskFixture.CreateAsync(remote: false);
        using var client = McpHttp.Client(f.Mcp, (await f.AuthorizeAsync()).AccessToken);
        var conversation = Guid.Parse(Started().Match(McpHttp.Text(await McpHttp.CallAsync(client, "ask", new { question = "Answer later" }))).Groups[1].Value);

        // The run is cancelled at once while no instance runs; a running instance stops at its next lease renewal.
        Assert.Matches($"^Corfedo AI (stopped working|is stopping) in conversation {conversation}",
            McpHttp.Text(await McpHttp.CallAsync(client, "ask_cancel", new { conversation_id = conversation })));
        Assert.StartsWith("Corfedo AI ended without an answer: cancelled",
            McpHttp.Text(await McpHttp.CallAsync(client, "ask_output", new { conversation_id = conversation, timeout = 60 })));
        Assert.StartsWith($"Nothing is running in conversation {conversation}: Corfedo AI's latest run has ended.",
            McpHttp.Text(await McpHttp.CallAsync(client, "ask_cancel", new { conversation_id = conversation })));
        Assert.Equal("not_found", McpHttp.Failure(await McpHttp.CallAsync(client, "ask_cancel", new { conversation_id = Guid.NewGuid() })).Code);

        Assert.Equal(conversation, Guid.Parse(Started().Match(McpHttp.Text(await McpHttp.CallAsync(client, "ask",
            new { question = "And then?", conversation_id = conversation }))).Groups[1].Value));
        Assert.StartsWith("Answer to And then?\n\n", McpHttp.Text(await McpHttp.CallAsync(client, "ask_output", new { conversation_id = conversation })));
    }
}
