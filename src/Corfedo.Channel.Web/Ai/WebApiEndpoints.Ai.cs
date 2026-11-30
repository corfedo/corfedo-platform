using System.Globalization;
using System.Net.ServerSentEvents;
using System.Text.Json;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Web;

public static partial class WebApiEndpoints
{
    // A client tool result of 64 KiB with its envelope.
    private const int ClientToolResultRequestBytes = AiClientToolResult.MaximumResultBytes + 1024;

    // Run watch and run actions. The tenant is the request host's workspace; mutations pass the antiforgery check of the Web API filter.
    private static void MapAi(RouteGroupBuilder secured)
    {
        var runs = secured.MapGroup("/ai/runs");
        runs.MapGet("/{runId:guid}/events", WatchAgentRun).WithName("browserWatchAgentRun")
            .Produces<BrowserAgentRunFrame>(200, "text/event-stream");
        MapConversations(secured);
        MapTraces(secured);
        runs.MapPost("/{runId:guid}/cancel", CancelAgentRun).WithName("browserCancelAgentRun");
        runs.MapPost("/{runId:guid}/client-tool-results", SubmitClientToolResult).WithName("browserSubmitClientToolResult")
            .Accepts<BrowserClientToolResult>("application/json").Produces<BrowserClientToolResultSubmission>();
    }

    /// <summary>
    /// Streams a run's journal as server-sent events. A reconnect resumes after <c>after</c> or the <c>Last-Event-ID</c> header. The stream
    /// lives at most the stream lifetime and while the session stays current, checked at the revalidation cadence; it ends quietly when the
    /// session, the membership or the run's journal stops admitting it, and the next connection reports why. Closing it never cancels the run.
    /// </summary>
    private static async Task<IResult> WatchAgentRun(Guid runId, long? after, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        [FromServices] IAuthenticationSessions sessions, [FromServices] InvocationLifetimeOptions lifetime, [FromServices] TimeProvider time,
        CancellationToken cancellationToken)
    {
        var cursor = after ?? (long.TryParse(context.Request.Headers["Last-Event-ID"], NumberStyles.None, CultureInfo.InvariantCulture, out var last) ? last : null);
        var unary = WebApiSecurity.Authority(context);
        var session = WebApiSecurity.Session(context);
        var tenant = WebApiSecurity.Workspace(context);
        var address = WebApiSecurity.Origin(context).NetworkAddress;
        var current = await sessions.RequireTenantSessionAsync(session, tenant, address, cancellationToken)
            ?? throw new OperationFailure(FailureCode.Unauthenticated, "A current browser session is required.");
        var authority = unary with { ValidUntil = lifetime.StreamDeadline(time.GetUtcNow(), current.ExpiresAt) };
        var frames = ChannelStream.RunAsync(authority, lifetime, time,
            ct => AgentRunWatchResumption.FollowAsync(gateway, new WatchAgentRunRequest { RunId = runId, AfterSequence = cursor }, authority, time, ct),
            async ct => await sessions.RequireTenantSessionAsync(session, tenant, address, ct) is not null, cancellationToken).GetAsyncEnumerator(cancellationToken);
        // The first frame is read before the response starts, so a refused watch is an ordinary failure response.
        try
        {
            if (!await frames.MoveNextAsync()) { await frames.DisposeAsync(); return TypedResults.NoContent(); }
        }
        catch { await frames.DisposeAsync(); throw; }
        context.Response.Headers["X-Accel-Buffering"] = "no";
        context.Response.RegisterForDisposeAsync(frames);
        return TypedResults.ServerSentEvents(Events(frames, context));
    }

    // A failure or the end of the admitted lifetime after the response started ends the stream; a disconnected client cancels it.
    private static async IAsyncEnumerable<SseItem<BrowserAgentRunFrame>> Events(IAsyncEnumerator<WatchAgentRunItem> frames, HttpContext context)
    {
        while (true)
        {
            yield return Event(frames.Current);
            try
            {
                if (!await frames.MoveNextAsync()) yield break;
            }
            catch (OperationFailure) { yield break; }
            catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested) { yield break; }
        }
    }

    private static SseItem<BrowserAgentRunFrame> Event(WatchAgentRunItem frame)
    {
        var browser = new BrowserAgentRunFrame
        {
            Kind = (BrowserAgentRunFrameKind)frame.Kind, Snapshot = frame.Snapshot is { } snapshot ? Snapshot(snapshot) : null,
            Text = frame.Text is { } text ? new() { StepNumber = text.StepNumber, Text = text.Text } : null, ThroughSequence = frame.ThroughSequence,
            Event = frame.Event is { } item ? new()
            {
                Sequence = item.Sequence, ExecutionVersion = item.ExecutionVersion, Kind = item.Kind, Payload = JsonElement.Parse(item.Payload)
            } : null,
            ResetReason = (BrowserAgentRunResetReason?)frame.ResetReason, LastCommittedSequence = frame.LastCommittedSequence
        };
        var (name, id) = frame.Kind switch
        {
            WatchAgentRunItemKind.Event => ("event", frame.Event!.Sequence),
            WatchAgentRunItemKind.SnapshotEnd => ("snapshot", frame.ThroughSequence),
            WatchAgentRunItemKind.Snapshot or WatchAgentRunItemKind.SnapshotText => ("snapshot", (long?)null),
            WatchAgentRunItemKind.Reset => ("reset", null),
            _ => ("heartbeat", null)
        };
        return new(browser, name) { EventId = id?.ToString(CultureInfo.InvariantCulture) };
    }

    private static BrowserAgentRunSnapshot Snapshot(AgentRunSnapshot snapshot) => new()
    {
        ThroughSequence = snapshot.ThroughSequence, Status = (BrowserAgentRunStatus)snapshot.Status, Outcome = (BrowserAgentRunOutcome?)snapshot.Outcome,
        FailureCategory = snapshot.FailureCategory, RootAgentInstanceId = snapshot.RootAgentInstanceId,
        Tools = [.. snapshot.Tools.Select(RunTool)],
        OpenWaits = [.. snapshot.OpenWaits.Select(x => new BrowserAgentRunOpenWait
        {
            ToolInvocationId = x.ToolInvocationId, AgentInstanceId = x.AgentInstanceId, Kind = (BrowserAgentWaitKind)x.Kind, Deadline = x.Deadline,
            ChildInstanceId = x.ChildInstanceId, Name = x.Name, Arguments = x.Arguments
        })],
        CompletedStepNumber = snapshot.CompletedStepNumber
    };

    private static async Task<Ok<BrowserAgentRunCancellation>> CancelAgentRun(Guid runId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new CancelAgentRunRequest { RunId = runId }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserAgentRunCancellation { Outcome = (BrowserCancelAgentRunOutcome)result.Outcome });
    }

    // The body is read here, under a limit that admits a full client tool result; other Web API requests keep the smaller limit.
    private static async Task<IResult> SubmitClientToolResult(Guid runId, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } body) body.MaxRequestBodySize = ClientToolResultRequestBytes;
        BrowserClientToolResult? request;
        try { request = await context.Request.ReadFromJsonAsync<BrowserClientToolResult>(cancellationToken); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or BadHttpRequestException)
        {
            return WebApiSecurity.Failure(FailureCode.InvalidArgument, "A client tool result names its tool invocation and has a JSON result of at most 64 KiB.");
        }
        if (request is null) return WebApiSecurity.Failure(FailureCode.InvalidArgument, "A client tool result is required.");
        var result = await gateway.InvokeAsync(new SubmitClientToolResultsRequest
        {
            RunId = runId, Results = [new() { ToolInvocationId = request.ToolInvocationId, Result = request.Result.GetRawText(), IsError = request.IsError }]
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserClientToolResultSubmission { Outcome = (BrowserClientToolResultOutcome)result.Outcomes.Single().Outcome });
    }
}
