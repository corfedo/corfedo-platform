using System.Globalization;
using System.Text;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Search;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Corfedo.Channel.Mcp.Ai;

/// <summary>
/// The MCP tools of Corfedo AI: <c>ask</c> starts a run and returns its conversation at once, <c>ask_output</c> waits for the
/// conversation's latest run and returns its answer, and <c>ask_cancel</c> cancels that run. They are offered while Corfedo AI is on for MCP
/// and the connection may invoke AI and read code; they are not in the shared catalog, so Corfedo AI itself never receives them.
/// </summary>
internal static class AskTools
{
    public const string Ask = "ask", AskOutput = "ask_output", AskCancel = "ask_cancel";
    public static readonly string[] Names = [Ask, AskOutput, AskCancel];

    private const TenantPermissions Tenant = TenantPermissions.AiInvoke | TenantPermissions.ConversationsRead | TenantPermissions.ConversationsWrite;
    private const RepositoryPermissions Repository = RepositoryPermissions.CodeRead | RepositoryPermissions.MetadataRead;

    /// <summary>Whether the connection's scopes allow the tools and Corfedo AI is on for MCP.</summary>
    public static async Task<bool> OfferedAsync(IServiceProvider? services, CancellationToken cancellationToken) =>
        await AvailabilityAsync(services, cancellationToken) == AskAvailability.Offered;

    /// <summary>Whether the tools are offered, and otherwise whether the connection's scopes or the workspace's MCP switch withholds them.</summary>
    public static async Task<AskAvailability> AvailabilityAsync(IServiceProvider? services, CancellationToken cancellationToken)
    {
        var authority = McpInvocation.Admitted(services);
        if ((authority.Permissions.Tenant & Tenant) != Tenant || (authority.Permissions.Repository & Repository) != Repository) return AskAvailability.NotGranted;
        var status = await McpInvocation.Gateway(services!).InvokeAsync(new GetAiClientAgentStatusRequest(), authority, cancellationToken);
        return status.Mcp ? AskAvailability.Offered : AskAvailability.Off;
    }

    /// <summary>The latest run of the conversation's latest message; a message has at least one run.</summary>
    public static async Task<AiConversationRun> LatestRunAsync(IGateway gateway, Guid conversation, InvocationAuthority authority,
        CancellationToken cancellationToken)
    {
        var read = await gateway.InvokeAsync(new GetConversationRequest { ConversationId = conversation, Limit = 1 }, authority, cancellationToken);
        return read.Messages[^1].Runs[^1];
    }
}

/// <summary>
/// Corfedo AI's tools for a connection: offered, not granted by its scopes, or off because the workspace does not offer Corfedo AI to MCP
/// clients.
/// </summary>
internal enum AskAvailability { Offered, NotGranted, Off }

internal sealed class AskTool : McpServerTool
{
    public override Tool ProtocolTool { get; } = ToolJson.Protocol<AskArguments>(AskTools.Ask,
        "Hands a question or task about the workspace's code to Corfedo AI, an agent that runs on the Corfedo server. It searches, "
        + "reads and runs scripts over many repositories and thousands of files, and reads dependencies and security findings, without "
        + "using your context. Use it for work that needs many searches or reads: how a mechanism works across repositories, every place "
        + "something is used, or a report over many files. It returns at once with a conversation_id; call ask_output with it to wait for "
        + "the answer. Pass the conversation_id to ask a follow-up in the same conversation.",
        new() { ReadOnlyHint = false, DestructiveHint = false, IdempotentHint = false, OpenWorldHint = false });

    public override IReadOnlyList<object> Metadata { get; } = [];

    public override async ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default)
    {
        var arguments = ToolJson.Read<AskArguments>(request);
        var gateway = McpInvocation.Gateway(McpInvocation.Services(request));
        var authority = McpInvocation.Authority(request);
        var sources = AiSourceRestriction.All;
        if (arguments.Repositories is { Length: > 0 } names)
        {
            // A name with * or ? is a glob over the whole owner/name; other names resolve as repository names do, by their trailing segments too.
            var resolved = await gateway.InvokeAsync(new ResolveRepositoriesRequest
            {
                Selection = [.. names.Distinct(StringComparer.OrdinalIgnoreCase).Select(x => x.IndexOfAny(['*', '?']) >= 0
                    ? (RepositorySelector)new RepositoryGlobSelector { Pattern = x } : new RepositoryNameSelector { Name = x })]
            }, authority, cancellationToken);
            sources = new() { Mode = AiSourceMode.Only, RepositoryIds = [.. resolved.Selection.Select(x => x.RepositoryId)] };
        }
        var started = await gateway.InvokeAsync(new StartAgentRunRequest
        {
            ConversationId = arguments.ConversationId, ClientMessageId = Guid.NewGuid(), Text = arguments.Question, Sources = sources
        }, authority, cancellationToken);
        return started.Outcome switch
        {
            StartAgentRunOutcome.Started => Text($"Corfedo AI is working on it in conversation {started.ConversationId}. Call ask_output with "
                + $"conversation_id \"{started.ConversationId}\" to wait for the answer.\n"),
            StartAgentRunOutcome.LimitExceeded => McpErrors.Typed("limit_exceeded",
                $"{(started.Limit!.Scope == AiLimitScope.Tenant ? "The workspace's" : "Your")} monthly AI spending limit is reached; it resets at "
                + started.Limit.ResetsAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture) + ".", request),
            StartAgentRunOutcome.ConversationBusy => McpErrors.Typed("conversation_busy",
                "Corfedo AI is still working in this conversation. Call ask_output to wait for its answer before asking again.", request),
            StartAgentRunOutcome.OtherSource => McpErrors.Typed("other_source", "The conversation continues where it started.", request),
            StartAgentRunOutcome.ProfileUnavailable => McpErrors.Typed("profile_unavailable",
                "The profile Corfedo AI uses for MCP is not available to you.", request),
            StartAgentRunOutcome.NoProfile => throw new InvalidOperationException("The MCP channel has no profile."),
            _ => throw new InvalidOperationException("Unknown start outcome.")
        };
    }

    private static CallToolResult Text(string text) => new() { Content = [new TextContentBlock { Text = text }] };
}

internal sealed class AskOutputTool : McpServerTool
{
    public override Tool ProtocolTool { get; } = ToolJson.Protocol<AskOutputArguments>(AskTools.AskOutput,
        "Waits for Corfedo AI's answer to the latest question of a conversation and returns it. Citations are locations such as "
        + "owner/repo/path:10-20 that read_file accepts, and files the answer returned are resource links you can read. Without block, or "
        + "when timeout seconds pass first, it reports that Corfedo AI is still working; call it again to keep waiting. Set timeout below "
        + "your MCP client's tool call timeout.",
        new() { ReadOnlyHint = true, OpenWorldHint = false });

    public override IReadOnlyList<object> Metadata { get; } = [];

    public override async ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default)
    {
        var arguments = ToolJson.Read<AskOutputArguments>(request);
        var services = McpInvocation.Services(request);
        var gateway = McpInvocation.Gateway(services);
        var conversation = arguments.ConversationId;
        var run = await AskTools.LatestRunAsync(gateway, conversation, McpInvocation.Authority(request), cancellationToken);
        if (run.Status == AiRunStatus.Terminal || arguments.Block == false) return Result(conversation, run, run.Tools.Count);

        var tools = run.Tools.Count;
        var progress = request.Params?.ProgressToken;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (arguments.Timeout is { } seconds) wait.CancelAfter(TimeSpan.FromSeconds(seconds));
        var ended = false;
        try
        {
            await AiRunWait.FollowAsync(gateway, McpInvocation.Stream(request), services.GetRequiredService<InvocationLifetimeOptions>(),
                services.GetRequiredService<TimeProvider>(), run.RunId, run.LastEventSequence, async () =>
                {
                    tools++;
                    if (progress is { } token)
                        await request.Server.NotifyProgressAsync(token,
                            new ProgressNotificationValue { Progress = tools, Message = $"{Count(tools, "tool call")} so far" }, cancellationToken: wait.Token);
                }, wait.Token);
            ended = true;
        }
        // The timeout or the admitted lifetime ended the wait; the run goes on.
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        catch (OperationFailure failure) when (failure.Code == FailureCode.DeadlineExceeded) { }
        if (!ended) return Result(conversation, run, tools);
        return Result(conversation, await AskTools.LatestRunAsync(gateway, conversation, await McpInvocation.RenewedAsync(request, cancellationToken), cancellationToken),
            tools);
    }

    private static CallToolResult Result(Guid conversation, AiConversationRun run, int tools)
    {
        if (run.Status != AiRunStatus.Terminal)
        {
            var state = run.Status == AiRunStatus.CancelRequested ? "is stopping" : "is still working";
            return new()
            {
                Content = [new TextContentBlock
                {
                    Text = $"Corfedo AI {state} in conversation {conversation} ({Count(tools, "tool call")} so far). Call ask_output again to keep waiting.\n"
                }]
            };
        }
        var text = new StringBuilder();
        if (Limited(run.Outcome) is { } limited) text.Append(limited).Append("\n\n");
        if (run.Completion?.Answer is { } answer) text.Append(AnswerText.Render(answer, run.Completion.Citations));
        else
            text.Append("Corfedo AI ended without an answer: ").Append(Label(run.Outcome)).Append(run.FailureCategory is { } category ? $" ({category})" : "")
                .Append('.');
        if (run.Artifacts.Count > 0)
        {
            text.Append("\n\nFiles Corfedo AI returned (read them as resources):");
            foreach (var artifact in run.Artifacts) text.Append("\n- ").Append(artifact.Name).Append(": ").Append(ConversationFileResource.Uri(conversation, artifact));
        }
        text.Append($"\n\nconversation_id: {conversation} (pass it to ask for a follow-up)\n");
        return new()
        {
            Content = [new TextContentBlock { Text = text.ToString() }, .. run.Artifacts.Select(x => new ResourceLinkBlock
            {
                Uri = ConversationFileResource.Uri(conversation, x), Name = x.Name, MimeType = x.MediaType, Size = x.Size
            })]
        };
    }

    private static string? Limited(AiRunOutcome? outcome) => outcome switch
    {
        AiRunOutcome.CompletedBudgetLimited => "The answer is limited: Corfedo AI reached its model call budget.",
        AiRunOutcome.CompletedTruncated => "The answer is limited: it was cut off at the output limit.",
        AiRunOutcome.CompletedDeadlineLimited => "The answer is limited: Corfedo AI reached its time limit.",
        _ => null
    };

    // The outcome's label in snake case, such as limit_reached.
    private static string Label(AiRunOutcome? outcome) => outcome is { } value
        ? string.Concat(value.ToString().Select((c, i) => char.IsUpper(c) ? (i > 0 ? "_" : "") + char.ToLowerInvariant(c) : c.ToString()))
        : "unknown";

    private static string Count(int count, string noun) => count.ToString(CultureInfo.InvariantCulture) + " " + noun + (count == 1 ? "" : "s");
}

internal sealed class AskCancelTool : McpServerTool
{
    public override Tool ProtocolTool { get; } = ToolJson.Protocol<AskCancelArguments>(AskTools.AskCancel,
        "Stops Corfedo AI's work on the latest question of a conversation, such as a question asked by mistake or one whose answer you "
        + "no longer need. The conversation stays and takes follow-up questions.",
        new() { ReadOnlyHint = false, DestructiveHint = true, IdempotentHint = true, OpenWorldHint = false });

    public override IReadOnlyList<object> Metadata { get; } = [];

    public override async ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default)
    {
        var conversation = ToolJson.Read<AskCancelArguments>(request).ConversationId;
        var gateway = McpInvocation.Gateway(McpInvocation.Services(request));
        var authority = McpInvocation.Authority(request);
        var run = await AskTools.LatestRunAsync(gateway, conversation, authority, cancellationToken);
        var cancelled = await gateway.InvokeAsync(new CancelAgentRunRequest { RunId = run.RunId }, authority, cancellationToken);
        var text = cancelled.Outcome switch
        {
            CancelAgentRunOutcome.Cancelled => $"Corfedo AI stopped working in conversation {conversation}.",
            CancelAgentRunOutcome.Requested => $"Corfedo AI is stopping in conversation {conversation}. Call ask_output to see how it ended.",
            CancelAgentRunOutcome.AlreadyEnded => $"Nothing is running in conversation {conversation}: Corfedo AI's latest run has ended. Call ask_output to read it.",
            _ => throw new InvalidOperationException("Unknown cancel outcome.")
        };
        return new() { Content = [new TextContentBlock { Text = text + "\n" }] };
    }
}
