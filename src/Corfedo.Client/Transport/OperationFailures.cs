using Corfedo.Contracts.Execution;
using Grpc.Core;
using MessagePack;

namespace Corfedo.Client.Transport;

/// <summary>
/// Maps <see cref="OperationFailure"/> to a gRPC status and back. The full failure travels in the <c>corfedo-failure-bin</c> trailer as the
/// MessagePack array <c>[code, message, candidates, status]</c> with the code as its <see cref="FailureCode"/> member name, so the client
/// rebuilds exactly the destination's failure. A code the client does not know, from a newer release, is rebuilt from the gRPC status with
/// the destination's message. Statuses without the trailer come from the transport itself; its resource exhaustion is the bound of
/// <see cref="OperationMessages.MaximumBytes"/> on remote calls.
/// </summary>
public static class OperationFailures
{
    public const string Trailer = "corfedo-failure-bin";
    private const string DestinationFailed = "The destination failed.";

    /// <summary>The gRPC status of a failure; internal failures never expose their message.</summary>
    public static Status StatusOf(OperationFailure failure) =>
        new(Status(failure.Code), failure.Code == FailureCode.Internal ? DestinationFailed : failure.Message);

    public static RpcException ToTransport(OperationFailure failure)
    {
        var status = StatusOf(failure);
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteArrayHeader(4);
        writer.Write(failure.Code.ToString());
        writer.Write(status.Detail);
        writer.WriteArrayHeader(failure.Candidates.Count);
        foreach (var candidate in failure.Candidates) writer.Write(candidate);
        writer.Write((int)status.StatusCode);
        writer.Flush();
        return new(status, new Metadata { { Trailer, buffer.WrittenSpan.ToArray() } });
    }

    public static OperationFailure ToApplication(RpcException error) =>
        error.Trailers.Get(Trailer) is { IsBinary: true } entry && Read(entry.ValueBytes) is { } failure ? failure
            : error.StatusCode == StatusCode.ResourceExhausted ? OperationMessages.TooLarge()
            : FromStatus(error.StatusCode, error.Status.Detail, "The destination is unavailable.");

    // Without a code the status names the failure; a transport status of Unavailable, Unimplemented or FailedPrecondition means an
    // unreachable destination or one of another build, whose message the caller replaces.
    private static OperationFailure FromStatus(StatusCode status, string detail, string? unavailable = null) => status switch
    {
        StatusCode.InvalidArgument => new(FailureCode.InvalidArgument, detail),
        StatusCode.NotFound => new(FailureCode.NotFound, detail),
        StatusCode.AlreadyExists => new(FailureCode.Conflict, detail),
        StatusCode.Aborted => new(FailureCode.RevisionChanged, detail),
        StatusCode.PermissionDenied => new(FailureCode.PermissionDenied, detail),
        StatusCode.Unauthenticated => new(FailureCode.Unauthenticated, detail),
        StatusCode.DeadlineExceeded => new(FailureCode.DeadlineExceeded, detail),
        StatusCode.ResourceExhausted => new(FailureCode.ResourceExhausted, detail),
        StatusCode.Unavailable or StatusCode.Unimplemented or StatusCode.FailedPrecondition => new(FailureCode.Unavailable, unavailable ?? detail),
        _ => new(FailureCode.Internal, DestinationFailed)
    };

    public static StatusCode Status(FailureCode code) => code switch
    {
        FailureCode.InvalidArgument or FailureCode.AmbiguousRepository => StatusCode.InvalidArgument,
        FailureCode.NotFound or FailureCode.RepositoryNotFound or FailureCode.ConversationDeleted => StatusCode.NotFound,
        FailureCode.Conflict or FailureCode.AlreadyExists => StatusCode.AlreadyExists,
        FailureCode.RevisionChanged => StatusCode.Aborted,
        FailureCode.PermissionDenied or FailureCode.NetworkNotAllowed => StatusCode.PermissionDenied,
        FailureCode.Unauthenticated => StatusCode.Unauthenticated,
        FailureCode.Unavailable => StatusCode.Unavailable,
        FailureCode.DeadlineExceeded => StatusCode.DeadlineExceeded,
        FailureCode.ResourceExhausted => StatusCode.ResourceExhausted,
        FailureCode.ContinuationExpired or FailureCode.FailedPrecondition => StatusCode.FailedPrecondition,
        _ => StatusCode.Internal
    };

    private static OperationFailure? Read(byte[] value)
    {
        try
        {
            var reader = new MessagePackReader(value);
            if (reader.ReadArrayHeader() != 4) return null;
            var name = reader.ReadString();
            var message = reader.ReadString();
            var count = reader.ReadArrayHeader();
            var candidates = new string[count];
            for (var i = 0; i < count; i++) candidates[i] = reader.ReadString() ?? "";
            var status = (StatusCode)reader.ReadInt32();
            if (name is null || message is null || !reader.End) return null;
            var code = Enum.TryParse<FailureCode>(name, out var parsed) && Enum.IsDefined(parsed) && parsed.ToString() == name ? parsed
                : FromStatus(status, message).Code;
            return new(code, message) { Candidates = candidates };
        }
        catch (Exception error) when (error is MessagePackSerializationException or EndOfStreamException)
        {
            return null;
        }
    }
}
