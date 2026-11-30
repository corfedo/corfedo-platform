using System.Diagnostics;
using Corfedo.Ai.Runs.Tools;
using Corfedo.Ai.Scripting.Calls;
using Corfedo.Ai.Scripting.Engine;
using Corfedo.Ai.Scripting.Limits;
using Corfedo.Ai.Scripting.Results;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Corfedo.Ai.Scripting;

/// <summary>
/// Runs a script of a run_script call. The invocation is run-bound, so its authority is the stored run's with the call's invocation ID; the
/// script's tool calls assert it to Gateway, which derives it again from the run while the call is started. The script first waits for a
/// slot of this process within its wall time, then reserves its calls from the run's script call limit. The script reads and writes the
/// conversation's files on this handler's database context, as the request allows.
/// </summary>
public sealed class RunAgentScriptHandler(ScriptEngine engine, ScriptSlots slots, ScriptingOptions options, CorfedoDbContext db, ScriptAuthority script,
    [FromKeyedServices(PlatformRole.AiScripts)] IGateway gateway, TimeProvider time, ILogger<RunAgentScriptHandler> logger)
    : IOperationHandler<RunAgentScriptRequest, RunAgentScriptResponse>
{
    public async ValueTask<RunAgentScriptResponse> Handle(RunAgentScriptRequest request, CancellationToken cancellationToken)
    {
        var (tenant, run) = (script.TenantId, script.RunId);
        var started = Stopwatch.GetTimestamp();
        using var slot = await slots.EnterAsync(options.WallTime - TimeSpan.FromSeconds(1), cancellationToken);
        if (slot is null)
            return Failed(ScriptFailure.Of(ScriptFailure.Busy, "All script slots of this server are in use; run the script again shortly.", retryable: true));
        var granted = await RunScriptCalls.ReserveAsync(db, tenant, run, options.CallsPerScript, cancellationToken);
        // Calls still in flight when the script ends are cancelled with it.
        using var running = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var files = request.Files == AgentScriptFiles.None ? null
            : new ScriptFiles(db, tenant, run, script.ToolInvocationId!.Value, request.Files, time, running.Token);
        var calls = new ScriptCalls(gateway, script.Authority, request.Tools.ToHashSet(StringComparer.Ordinal),
            request.DirectTools.ToHashSet(StringComparer.Ordinal), options.CallsPerScript, granted, options.CallConcurrency, logger, running.Token)
        {
            Files = files
        };
        try
        {
            var result = await engine.RunAsync(request.Code, calls, options.WallTime - Stopwatch.GetElapsedTime(started), cancellationToken);
            await running.CancelAsync();
            if (files is not null) await files.DrainAsync();
            var content = ScriptResults.Render(result, calls, options.ResultBytes);
            // Versions the script wrote stay when it fails afterwards, and so does the evidence their citations name.
            var written = files?.Items.Where(x => !content.Items.Contains(x)) ?? [];
            return new()
            {
                Content = content.Content, ErrorCode = result.Failure?.Code, Items = [.. content.Items.Concat(written).Select(Item)], Calls = calls.Calls,
                Citations = [.. content.Citations.Select(x => new AgentScriptCitation { Offset = x.Offset, Item = x.Item })]
            };
        }
        finally
        {
            if (files is not null) await files.DrainAsync();
            // Unused calls go back to the run even when the script was cancelled.
            try { await RunScriptCalls.ReleaseAsync(db, tenant, run, granted - calls.Calls, CancellationToken.None); }
            catch (Exception error) { logger.ScriptCallsNotReleased(run, script.ToolInvocationId, error); }
        }
    }

    private static RunAgentScriptResponse Failed(ScriptFailure failure) => new()
    {
        Content = ToolResults.Failure(failure.Code, failure.Message, failure.Retryable), ErrorCode = failure.Code, Items = [], Calls = 0
    };

    private static AgentScriptItem Item(ToolItem item) => new()
    {
        Kind = (AgentScriptItemKind)item.Kind, RepositoryId = item.RepositoryId, Repository = item.Repository, Revision = item.Revision,
        Path = item.Path, Advisory = item.Advisory, FindingId = item.FindingId, LineCount = item.LineCount,
        Lines = [.. item.Lines.Select(x => new AgentScriptLines { Start = x.Start, End = x.End })]
    };
}

internal static partial class RunAgentScriptLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Unused script calls of tool call {Invocation} of run {Run} were not given back to the run.")]
    internal static partial void ScriptCallsNotReleased(this ILogger logger, Guid run, Guid? invocation, Exception error);
}
