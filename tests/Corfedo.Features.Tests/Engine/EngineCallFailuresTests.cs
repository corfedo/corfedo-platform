using Corfedo.Contracts.Execution;
using Corfedo.Features.Engine;
using Grpc.Core;

namespace Corfedo.Features.Tests.Engine;

[Trait("Category", "Unit")]
public sealed class EngineCallFailuresTests
{
    public static TheoryData<FailureCode, StatusCode> Codes() => new()
    {
        { FailureCode.Internal, StatusCode.Internal },
        { FailureCode.InvalidArgument, StatusCode.InvalidArgument },
        { FailureCode.AmbiguousRepository, StatusCode.InvalidArgument },
        { FailureCode.NotFound, StatusCode.NotFound },
        { FailureCode.RepositoryNotFound, StatusCode.NotFound },
        { FailureCode.ConversationDeleted, StatusCode.NotFound },
        { FailureCode.Conflict, StatusCode.AlreadyExists },
        { FailureCode.PermissionDenied, StatusCode.PermissionDenied },
        { FailureCode.NetworkNotAllowed, StatusCode.PermissionDenied },
        { FailureCode.Unauthenticated, StatusCode.Unauthenticated },
        { FailureCode.Unavailable, StatusCode.Unavailable },
        { FailureCode.DeadlineExceeded, StatusCode.DeadlineExceeded },
        { FailureCode.ResourceExhausted, StatusCode.ResourceExhausted },
        { FailureCode.ContinuationExpired, StatusCode.FailedPrecondition },
        { FailureCode.FailedPrecondition, StatusCode.FailedPrecondition },
        { FailureCode.RevisionChanged, StatusCode.Aborted },
        { FailureCode.AlreadyExists, StatusCode.AlreadyExists }
    };

    // Every member has a row, so a member added without its own mapping fails here.
    [Theory]
    [MemberData(nameof(Codes))]
    public void Each_code_has_its_status_and_only_an_internal_failure_hides_its_message(FailureCode code, StatusCode expected)
    {
        Assert.Equal(Enum.GetValues<FailureCode>().Length, Codes().Count);
        var status = EngineCallFailures.StatusOf(new OperationFailure(code, "The node record is stale."));
        Assert.Equal(expected, EngineCallFailures.Status(code));
        Assert.Equal(expected, status.StatusCode);
        Assert.Equal(code == FailureCode.Internal ? "The destination failed." : "The node record is stale.", status.Detail);
    }
}
