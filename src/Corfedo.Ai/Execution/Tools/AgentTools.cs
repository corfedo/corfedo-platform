using Corfedo.Ai.Conversations;
using Corfedo.Ai.Files.Tools;
using Corfedo.Ai.Runs.Tools;
using Corfedo.Ai.Prompts;
using Corfedo.Ai.Execution.Claims;
using Corfedo.Ai.Execution.Writing;
using System.Text;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Ai;
using Corfedo.Runtime.Execution;
using Corfedo.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Corfedo.Ai.Execution.Tools;

/// <summary>
/// Executes the tool calls of a model response. Tools read, except the file tools, which also write the conversation's files; a failure is a
/// result, not a loop failure. Code tools call Gateway as the run-bound AI executor with the run's authority and the call's invocation ID;
/// Gateway derives the authority again from the stored run. run_script runs in the script role with the same authority, whose calls Gateway
/// derives alike. Each returned item names a thing of the conversation's evidence whose citation key the result carries; a script's items are
/// those whose refs its output or the files it wrote contained, and their keys go where the refs stood.
/// </summary>
public sealed class AgentTools([FromKeyedServices(PlatformRole.AiExecutor)] IGateway gateway, OperationInvoker invoker, AgentFiles files,
    InvocationLifetimeOptions lifetime, TimeProvider time, ILogger<AgentTools> logger)
{
    internal async Task<ToolOutcome> ExecuteAsync(AgentClaim claim, Guid invocation, string name, string arguments, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!claim.Tools.Any(x => x.Name == name))
            return ToolOutcome.Failure(FailureCode.InvalidArgument, $"The tool {name} is not available in this run.");
        if (name == CoreTools.RunScript) return await ScriptAsync(claim, invocation, arguments, cancellationToken);
        if (FileTools.Names.Contains(name)) return await files.ExecuteAsync(claim, invocation, name, arguments, cancellationToken);
        // An offered tool without an executor in this process is reported to the model as unavailable.
        if (!CoreTools.CatalogTools.Contains(name))
            return ToolOutcome.Failure(FailureCode.Unavailable, $"The tool {name} is not available at the moment.");
        ToolResult result;
        try
        {
            result = await ToolCalls.CallAsync(gateway, name, arguments, Authority(claim, invocation), cancellationToken);
        }
        catch (OperationFailure failure)
        {
            logger.ToolRefused(claim.Fence.RunId, invocation, name, failure.Code, failure.Message);
            return ToolOutcome.Failure(ToolFailures.Of(failure));
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.ToolFailed(claim.Fence.RunId, invocation, name, error);
            return ToolOutcome.Failure(FailureCode.Internal, "The tool failed.");
        }
        if (result is ToolUnread unread) return ToolOutcome.Failure(ToolFailures.Of(unread));
        if (result is ToolUnresolved unresolved) return ToolOutcome.Failure(ToolFailures.Of(unresolved));
        var tool = (ToolOutput)result;
        if (await EvidenceAsync(claim, tool.Items, cancellationToken) is not { } assigned)
            return ToolOutcome.Failure(FailureCode.Unavailable, "The run is no longer open.");
        var (ordinals, evidence) = assigned;
        return new()
        {
            Content = tool.Render([.. ordinals.Select(AgentEvidenceWrite.Key)]),
            ResultCount = tool.ResultCount,
            Evidence = evidence
        };
    }

    // A script calls the run's catalog tools; the run's other tools are named to it so it can tell why they are called directly.
    private async Task<ToolOutcome> ScriptAsync(AgentClaim claim, Guid invocation, string arguments, CancellationToken cancellationToken)
    {
        RunScriptArguments script;
        try { script = ToolArguments.Read<RunScriptArguments>(arguments); }
        catch (OperationFailure failure) { return ToolOutcome.Failure(ToolFailures.Of(failure)); }
        if (Encoding.UTF8.GetByteCount(script.Code) > RunAgentScriptRequest.MaximumCodeBytes)
            return ToolOutcome.Failure(ToolFailure.Of(FailureCode.InvalidArgument, "A script has at most 64 KiB of code; write a shorter one.") with
            {
                Code = "script_too_large"
            });
        var tools = claim.Tools.Where(x => x.Kind == AiToolKind.Core && CoreTools.CatalogTools.Contains(x.Name)).Select(x => x.Name).ToArray();
        RunAgentScriptResponse response;
        try
        {
            response = await gateway.InvokeAsync(new RunAgentScriptRequest
            {
                Code = script.Code, Tools = tools, DirectTools = [.. claim.Tools.Select(x => x.Name).Except(tools)],
                Files = FileTools.ScriptAccess(claim.Tools.Select(x => x.Name))
            }, Authority(claim, invocation), cancellationToken);
        }
        catch (OperationFailure failure)
        {
            logger.ToolRefused(claim.Fence.RunId, invocation, CoreTools.RunScript, failure.Code, failure.Message);
            return ToolOutcome.Failure(ScriptFailure(failure));
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.ToolFailed(claim.Fence.RunId, invocation, CoreTools.RunScript, error);
            return ToolOutcome.Failure(FailureCode.Internal, "The script failed.");
        }
        if (await EvidenceAsync(claim, [.. response.Items.Select(Item)], cancellationToken) is not { } assigned)
            return ToolOutcome.Failure(FailureCode.Unavailable, "The run is no longer open.");
        var (ordinals, evidence) = assigned;
        // A failed script's items are those of the files it wrote before it failed; its content keeps its refs.
        if (response.ErrorCode is not null) return new() { Content = response.Content, ErrorCode = response.ErrorCode, Evidence = evidence };
        return new()
        {
            Content = Cited(response.Content, response.Citations, ordinals),
            ResultCount = response.Items.Count,
            Evidence = evidence
        };
    }


    private InvocationAuthority Authority(AgentClaim claim, Guid invocation) =>
        claim.Authority.Invocation(invocation, time.GetUtcNow() + lifetime.MaximumUnaryLifetime);

    // The ordinals of the items' evidence, and its entries: items naming the same thing share one key and one entry with the lines of all of
    // them. Null when the run is no longer open; a stopped run commits no result, and its writer stops the loop.
    private async Task<(IReadOnlyList<int> Ordinals, IReadOnlyList<AgentEvidenceWrite> Evidence)?> EvidenceAsync(AgentClaim claim,
        IReadOnlyList<ToolItem> items, CancellationToken cancellationToken)
    {
        if (items.Count == 0) return ([], []);
        if (await invoker.InvokeSystemAsync(new AssignEvidence { Fence = claim.Fence, Items = [.. items.Select(EvidenceIdentity.Of)] }, cancellationToken) is not { } ordinals)
            return null;
        return (ordinals, [.. items.Select((x, rank) => (Item: x, Rank: rank, Ordinal: ordinals[rank])).GroupBy(x => x.Ordinal)
            .Select(x => new AgentEvidenceWrite
            {
                Ordinal = x.Key, Identity = EvidenceIdentity.Of(x.First().Item), RepositoryName = x.First().Item.Repository, Rank = x.First().Rank,
                Lines = [.. x.SelectMany(y => y.Item.Lines).DistinctBy(y => (y.Start, y.End)).Select(y => new EvidenceLines { Start = y.Start, End = y.End })]
            })]);
    }

    // The script call itself failed: the script role is unreachable or busy, or the script outlived the call.
    private static ToolFailure ScriptFailure(OperationFailure failure) => failure.Code switch
    {
        FailureCode.Unavailable or FailureCode.ResourceExhausted => ToolFailure.Of(failure.Code, "Scripts cannot run at the moment; try again shortly.", retryable: true),
        FailureCode.DeadlineExceeded => ToolFailure.Of("script_timed_out", "The script ran too long; make fewer calls or split the work into several scripts."),
        FailureCode.InvalidArgument => ToolFailure.Of(failure.Code, failure.Message),
        _ => ToolFailure.Of(FailureCode.Internal, "The script failed.")
    };

    private static ToolItem Item(AgentScriptItem item) => new()
    {
        Kind = (ToolItemKind)item.Kind, RepositoryId = item.RepositoryId, Repository = item.Repository, Revision = item.Revision, Path = item.Path,
        Advisory = item.Advisory, FindingId = item.FindingId, LineCount = item.LineCount,
        Lines = [.. item.Lines.Select(x => new ToolLines { Start = x.Start, End = x.End })]
    };

    // The script's content with each item's citation key where its ref stood.
    private static string Cited(string content, IReadOnlyList<AgentScriptCitation> citations, IReadOnlyList<int> ordinals)
    {
        var text = new StringBuilder(content.Length + citations.Count * 4);
        var copied = 0;
        foreach (var citation in citations)
        {
            text.Append(content, copied, citation.Offset - copied).Append(AgentEvidenceWrite.Key(ordinals[citation.Item]));
            copied = citation.Offset;
        }
        return text.Append(content, copied, content.Length - copied).ToString();
    }

    internal static ToolOutcome OverLimit(int limit) =>
        ToolOutcome.Failure(FailureCode.InvalidArgument, $"A response may make at most {limit} tool calls; this call was not run.");
}

internal static partial class AgentToolsLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Tool call {Invocation} ({Tool}) of run {Run} failed.")]
    internal static partial void ToolFailed(this ILogger logger, Guid run, Guid invocation, string tool, Exception error);

    // The model receives the failure as the tool result; the log keeps the code and message so a refusal can be traced to its limit.
    [LoggerMessage(Level = LogLevel.Information, Message = "Tool call {Invocation} ({Tool}) of run {Run} returned {Code}: {Detail}")]
    internal static partial void ToolRefused(this ILogger logger, Guid run, Guid invocation, string tool, FailureCode code, string detail);
}
