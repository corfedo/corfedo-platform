using Corfedo.Contracts.Execution;
using Grpc.Core;

namespace Corfedo.Features.Engine;

/// <summary>
/// How the engine protocol surfaces a platform failure to an engine node: the gRPC status of each <see cref="FailureCode"/>, with the
/// failure's message as its detail. Internal failures never expose their message.
/// </summary>
public static class EngineCallFailures
{
    private const string DestinationFailed = "The destination failed.";

    /// <summary>The gRPC status of a failure; internal failures never expose their message.</summary>
    public static Status StatusOf(OperationFailure failure) =>
        new(Status(failure.Code), failure.Code == FailureCode.Internal ? DestinationFailed : failure.Message);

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
}
