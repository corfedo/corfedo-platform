using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Execution;
using Microsoft.AspNetCore.Http;

namespace Corfedo.Channel.Api;

/// <summary>
/// Writes public run events as server-sent events: the event name is the event's type, the id its journal sequence, and a heartbeat is a
/// comment line. A failure after the response started ends the stream with an <c>error</c> event; a disconnected client ends it quietly.
/// Closing the stream never cancels the run.
/// </summary>
internal sealed class AiEventStream(IAsyncEnumerator<AiRunEvent?> events) : IResult
{
    private static readonly Dictionary<Type, string> Names = typeof(AiRunEvent).GetCustomAttributes<JsonDerivedTypeAttribute>()
        .ToDictionary(x => x.DerivedType, x => (string)x.TypeDiscriminator!);
    private static readonly byte[] Heartbeat = ": heartbeat\n\n"u8.ToArray();

    /// <summary>
    /// Starts the events once their first item is read, so a request refused before it is an ordinary failure response.
    /// </summary>
    public static async Task<IResult> StartAsync(HttpContext http, IAsyncEnumerable<AiRunEvent?> events)
    {
        var reader = events.GetAsyncEnumerator(http.RequestAborted);
        try
        {
            if (!await reader.MoveNextAsync()) { await reader.DisposeAsync(); return Results.NoContent(); }
        }
        catch { await reader.DisposeAsync(); throw; }
        http.Response.RegisterForDisposeAsync(reader);
        return new AiEventStream(reader);
    }

    public async Task ExecuteAsync(HttpContext http)
    {
        http.Response.ContentType = "text/event-stream";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        var body = http.Response.Body;
        var aborted = http.RequestAborted;
        try
        {
            do
            {
                await body.WriteAsync(events.Current is { } item ? Encode(item) : Heartbeat, aborted);
                await body.FlushAsync(aborted);
            }
            while (await events.MoveNextAsync());
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested) { }
        catch (Exception failure) when (failure is OperationFailure or OperationCanceledException && !aborted.IsCancellationRequested)
        {
            await body.WriteAsync(Encode(Error(failure as OperationFailure ?? Expired)), aborted);
            await body.FlushAsync(aborted);
        }
    }

    /// <summary>The end of the admitted lifetime while the stream waits, which cancels it.</summary>
    public static readonly OperationFailure Expired = new(FailureCode.DeadlineExceeded, "The stream exceeded its admitted lifetime.");

    /// <summary>
    /// The error event of a failure: the end of the admitted lifetime is <c>credential_expired</c>, which a client recovers from by refreshing
    /// its credential and reattaching; a revoked connection or access is <c>permission_denied</c>.
    /// </summary>
    public static AiRunErrorEvent Error(OperationFailure failure) => failure.Code switch
    {
        FailureCode.DeadlineExceeded => new() { Code = "credential_expired", Message = "The credential expired. Refresh it and reattach.", Retryable = true },
        FailureCode.Unauthenticated or FailureCode.PermissionDenied =>
            new() { Code = FailureCode.PermissionDenied.PublicName(), Message = "Current access does not permit this operation.", Retryable = false },
        FailureCode.Unavailable => new() { Code = failure.Code.PublicName(), Message = "The operation is temporarily unavailable.", Retryable = true },
        FailureCode.NotFound or FailureCode.ConversationDeleted => new() { Code = failure.Code.PublicName(), Message = "The requested resource is unavailable.", Retryable = false },
        _ => new() { Code = FailureCode.Internal.PublicName(), Message = "The operation failed.", Retryable = false }
    };

    private static byte[] Encode(AiRunEvent item)
    {
        var text = new StringBuilder("event: ").Append(Names[item.GetType()]).Append('\n');
        if (Sequence(item) is { } sequence) text.Append("id: ").Append(sequence).Append('\n');
        text.Append("data: ").Append(JsonSerializer.Serialize(item, ApiJson.Options)).Append("\n\n");
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    // Events derived from the journal carry its sequence as their id.
    private static string? Sequence(AiRunEvent item) => item switch
    {
        AiRunSnapshotEvent x => x.Sequence, AiRunStatusEvent x => x.Sequence, AiTextDeltaEvent x => x.Sequence, AiTextDiscardedEvent x => x.Sequence,
        AiStepCompletedEvent x => x.Sequence, AiToolStartedEvent x => x.Sequence, AiToolCompletedEvent x => x.Sequence, AiToolRequestedEvent x => x.Sequence,
        AiRunRequiresActionEvent x => x.Sequence, AiRunCompletedEvent x => x.Sequence, _ => null
    };
}
