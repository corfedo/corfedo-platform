using System.Globalization;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using App = Corfedo.Contracts.Ai;

namespace Corfedo.Channel.Api;

// AI endpoints: a message or tool-result request starts or continues a run and streams it, or without streaming waits for it to end or
// to require client tool results; reattach, run state, cancellation, profiles and conversation history. Long-lived requests are admitted
// for the credential's lifetime, at most the maximum stream lifetime.
public static partial class ApiEndpoints
{
    // A message of 100,000 characters with client tools, an output schema and context; client tool results of 64 KiB each.
    private const int MessageRequestBytes = 1024 * 1024;
    private const int ToolResultsRequestBytes = App.SubmitClientToolResultsRequest.MaximumResults * (App.AiClientToolResult.MaximumResultBytes + 1024) + 4096;

    private static void MapAi(RouteGroupBuilder group)
    {
        // The description replaces the event stream's schema with the event union; see ApiDescription.
        group.MapPost("/ai/messages", SendMessage).WithName("sendAiMessage").Accepts<SendAiMessage>("application/json", "*/*")
            .Produces<AiRunResult>(200, "application/json", "text/event-stream");
        group.MapPost("/ai/conversations/{conversationId:guid}/tool-results", SubmitToolResults).WithName("submitAiToolResults")
            .Accepts<SubmitAiToolResults>("application/json", "*/*").Produces<AiRunResult>(200, "application/json", "text/event-stream");
        group.MapGet("/ai/runs/{runId:guid}/events", Reattach).WithName("streamAiRunEvents").Produces<AiRunEvent>(200, "text/event-stream");
        group.MapGet("/ai/runs/{runId:guid}", GetRun).WithName("getAiRun").Produces<AiRunEvent>();
        group.MapPost("/ai/runs/{runId:guid}/cancel", CancelRun).WithName("cancelAiRun").Produces<AiRunCancellation>();
        group.MapGet("/ai/profiles", ListProfiles).WithName("listAiProfiles").Produces<AiProfileList>();
        group.MapGet("/ai/conversations", ListConversations).WithName("listAiConversations").Produces<AiConversationPage>();
        group.MapGet("/ai/conversations/{conversationId:guid}", GetConversation).WithName("getAiConversation").Produces<AiConversation>();
        group.MapDelete("/ai/conversations/{conversationId:guid}", DeleteConversation).WithName("deleteAiConversation").Produces(204);
    }

    private static async Task<IResult> SendMessage(HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway,
        [FromServices] InvocationLifetimeOptions lifetime, [FromServices] TimeProvider time, CancellationToken ct)
    {
        OnlyQuery(http);
        if (MissingScope(http, start: true) is { } missing) return missing;
        var request = await ReadAsync<SendAiMessage>(http, ct, MessageRequestBytes);
        // Named repositories and saved contexts become IDs first; the start checks access to them again.
        var resolved = AiMapping.Resolution(request) is { } resolution ? await gateway.InvokeAsync(resolution, Authority(http), ct) : null;
        var started = await gateway.InvokeAsync(AiMapping.ToApplication(request, resolved), Authority(http), ct);
        if (Refused(http, started) is { } refused) return refused;
        var reader = Reader(http, gateway, lifetime, time, started.RunId!.Value);
        var first = new AiRunStartedEvent
        {
            RunId = started.RunId.Value, ConversationId = started.ConversationId!.Value, MessageId = started.MessageId!.Value, ProfileId = started.ProfileId!.Value
        };
        // A repeated message streams its run from the start, as the first request did.
        var events = reader.ReadAsync(started.AfterSequence, ct);
        return request.Stream == true
            ? await AiEventStream.StartAsync(http, Prepend(first, events))
            : Results.Json(await WaitAsync(http, reader, events, first.ConversationId, first.MessageId, null), ApiJson.Options);
    }

    private static async Task<IResult> SubmitToolResults(Guid conversationId, HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway,
        [FromServices] InvocationLifetimeOptions lifetime, [FromServices] TimeProvider time, CancellationToken ct)
    {
        OnlyQuery(http);
        if (MissingScope(http, start: false) is { } missing) return missing;
        var request = await ReadAsync<SubmitAiToolResults>(http, ct, ToolResultsRequestBytes);
        var after = request.After is { } cursor ? NonNegative(cursor) : (long?)null;
        var submitted = await gateway.InvokeAsync(AiMapping.ToApplication(conversationId, request), Authority(http), ct);
        // Calls of no run of this conversation started on this connection are not disclosed one by one.
        if (submitted.RunId is not { } run) throw new OperationFailure(FailureCode.InvalidArgument, "The calls belong to no run of this conversation.");
        var outcomes = AiMapping.ToPublic(submitted.Outcomes);
        var reader = Reader(http, gateway, lifetime, time, run);
        var events = reader.ReadAsync(after, ct);
        return request.Stream == true
            ? await AiEventStream.StartAsync(http, Prepend(new AiToolResultsOutcomesEvent { RunId = run, Outcomes = outcomes }, events))
            : Results.Json(await WaitAsync(http, reader, events, conversationId, null, outcomes), ApiJson.Options);
    }

    private static async Task<IResult> Reattach(Guid runId, HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway,
        [FromServices] InvocationLifetimeOptions lifetime, [FromServices] TimeProvider time, CancellationToken ct)
    {
        OnlyQuery(http, "after");
        if (MissingScope(http, start: false) is { } missing) return missing;
        var after = http.Request.Query["after"].FirstOrDefault() is { } query ? NonNegative(query)
            : http.Request.Headers["Last-Event-ID"].FirstOrDefault() is { } last ? NonNegative(last) : (long?)null;
        return await AiEventStream.StartAsync(http, Reader(http, gateway, lifetime, time, runId).ReadAsync(after, ct));
    }

    private static async Task<IResult> GetRun(Guid runId, HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway,
        [FromServices] InvocationLifetimeOptions lifetime, [FromServices] TimeProvider time, CancellationToken ct)
    {
        OnlyQuery(http);
        if (MissingScope(http, start: false) is { } missing) return missing;
        AiRunEvent snapshot = await Reader(http, gateway, lifetime, time, runId).ReadSnapshotAsync(ct);
        return Results.Json(snapshot, ApiJson.Options);
    }

    private static async Task<IResult> CancelRun(Guid runId, HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct)
    {
        OnlyQuery(http);
        if (MissingScope(http, start: false) is { } missing) return missing;
        var result = await gateway.InvokeAsync(new App.CancelAgentRunRequest { RunId = runId }, Authority(http), ct);
        return Results.Json(new AiRunCancellation { Outcome = Enum.Parse<AiCancelOutcome>(result.Outcome.ToString()) }, ApiJson.Options);
    }

    private static async Task<IResult> ListProfiles(HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct)
    {
        OnlyQuery(http);
        if (MissingScope(http, start: false) is { } missing) return missing;
        var profiles = await gateway.InvokeAsync(new App.ListAvailableAiProfilesRequest(), Authority(http), ct);
        return Results.Json(AiMapping.ToPublic(profiles), ApiJson.Options);
    }

    // The conversations the caller started through the API, most recently active first.
    private static async Task<IResult> ListConversations(HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct)
    {
        OnlyQuery(http, "limit", "cursor");
        if (MissingScope(http, start: false) is { } missing) return missing;
        var limit = http.Request.Query["limit"].FirstOrDefault();
        var result = await gateway.InvokeAsync(new App.ListConversationsRequest
        {
            Source = App.AiConversationSourceFilter.Api, Cursor = http.Request.Query["cursor"].FirstOrDefault(), Limit = limit is null ? 50 : Int32(limit)
        }, Authority(http), ct);
        return Results.Json(AiMapping.ToPublic(result), ApiJson.Options);
    }

    private static async Task<IResult> GetConversation(Guid conversationId, HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway,
        CancellationToken ct)
    {
        OnlyQuery(http, "limit", "beforeOrdinal");
        if (MissingScope(http, start: false) is { } missing) return missing;
        var (limit, before) = (http.Request.Query["limit"].FirstOrDefault(), http.Request.Query["beforeOrdinal"].FirstOrDefault());
        var result = await gateway.InvokeAsync(new App.GetConversationRequest
        {
            ConversationId = conversationId, Limit = limit is null ? 20 : Int32(limit), BeforeOrdinal = before is null ? null : Int32(before)
        }, Authority(http), ct);
        return Results.Json(AiMapping.ToPublic(result), ApiJson.Options);
    }

    private static async Task<IResult> DeleteConversation(Guid conversationId, HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway,
        CancellationToken ct)
    {
        OnlyQuery(http);
        if (MissingScope(http, start: false) is { } missing) return missing;
        await gateway.InvokeAsync(new App.DeleteConversationRequest { ConversationId = conversationId }, Authority(http), ct);
        return Results.NoContent();
    }

    // AI endpoints need corfedo:ai:invoke. It grants no repository read, so a start also needs the code read its tools use instead of
    // starting a run whose tools fail.
    private static IResult? MissingScope(HttpContext http, bool start)
    {
        var permissions = Authority(http).Permissions;
        const TenantPermissions ai = TenantPermissions.AiInvoke | TenantPermissions.ConversationsRead | TenantPermissions.ConversationsWrite;
        if ((permissions.Tenant & ai) != ai) return MissingScope(http, ClientScopes.AiInvoke);
        const RepositoryPermissions read = RepositoryPermissions.CodeRead | RepositoryPermissions.MetadataRead;
        return start && (permissions.Repository & read) != read ? MissingScope(http, ClientScopes.RepositoriesCodeRead) : null;
    }

    private static IResult MissingScope(HttpContext http, string scope) =>
        ApiErrors.Typed(http, "missing_scope", $"The credential lacks the scope {scope}.", StatusCodes.Status403Forbidden, scope);

    // A start that started nothing stored nothing.
    private static IResult? Refused(HttpContext http, App.StartAgentRunResponse started) => started.Outcome switch
    {
        App.StartAgentRunOutcome.Started => null,
        App.StartAgentRunOutcome.LimitExceeded => Conflict(http, "limit_exceeded", "A monthly AI spending limit is reached.", AiMapping.Limit(started.Limit!)),
        App.StartAgentRunOutcome.OtherSource => Conflict(http, "other_source", "The conversation continues where it started."),
        App.StartAgentRunOutcome.ProfileUnavailable => Conflict(http, "profile_unavailable", "The profile set for API access is not available to the caller."),
        // The API channel answers only while its agent is on, which requires a profile.
        App.StartAgentRunOutcome.NoProfile => throw new InvalidOperationException("The API channel has no profile."),
        App.StartAgentRunOutcome.ConversationBusy => Conflict(http, "conversation_busy", "A run of the conversation is in progress."),
        App.StartAgentRunOutcome.ClientMessageConflict => Conflict(http, "client_message_conflict", "The client message ID belongs to another request."),
        _ => throw new InvalidOperationException("Unknown start outcome.")
    };

    private static IResult Conflict(HttpContext http, string code, string message, ApiSpendingLimit? limit = null) =>
        ApiErrors.Typed(http, code, message, StatusCodes.Status409Conflict, limit: limit);

    private static AiRunReader Reader(HttpContext http, IGateway gateway, InvocationLifetimeOptions lifetime, TimeProvider time, Guid run) =>
        new(gateway, http.Features.Get<ClientStreamAdmission>() ?? throw new InvalidOperationException("Client admission is required."), lifetime, time, run);

    // Waits for the run to end or to require client tool results, at most until the request's admitted lifetime ends; then the run is
    // reported as it was, with the sequence to reattach after.
    private static async Task<AiRunResult> WaitAsync(HttpContext http, AiRunReader reader, IAsyncEnumerable<AiRunEvent?> events, Guid conversation,
        Guid? message, IReadOnlyList<AiToolResultStatus>? outcomes)
    {
        AiRunEvent? last = null;
        try
        {
            await foreach (var item in events) last = item ?? last;
        }
        catch (Exception failure) when (failure is OperationFailure { Code: FailureCode.DeadlineExceeded }
            || (failure is OperationCanceledException && !http.RequestAborted.IsCancellationRequested))
        {
            last = null;
        }

        var result = new AiRunResult
        {
            RunId = reader.Run,
            ConversationId = conversation,
            MessageId = message,
            Status = reader.Status,
            RequiredCalls = [],
            Sequence = ApiNumbers.Format(reader.Sequence),
            Outcomes = outcomes
        };
        return last switch
        {
            AiRunCompletedEvent x => result with { Outcome = x.Outcome, FailureCategory = x.FailureCategory, Answer = x.Answer, Citations = x.Citations, Usage = x.Usage },
            AiRunSnapshotEvent { Status: AiRunStatus.Ended } x => result with
            {
                Outcome = x.Outcome, FailureCategory = x.FailureCategory, Answer = x.Answer, Citations = x.Citations, Usage = x.Usage
            },
            AiRunRequiresActionEvent x => result with { RequiredCalls = x.Calls },
            _ => result
        };
    }

    private static async IAsyncEnumerable<AiRunEvent?> Prepend(AiRunEvent first, IAsyncEnumerable<AiRunEvent?> events)
    {
        yield return first;
        await foreach (var item in events) yield return item;
    }

    private static long NonNegative(string value) => ApiNumbers.Int64(value) is var parsed and >= 0 ? parsed : throw ApiNumbers.Invalid();

    private static int Int32(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
        && parsed.ToString(CultureInfo.InvariantCulture) == value ? parsed : throw ApiNumbers.Invalid();
}
