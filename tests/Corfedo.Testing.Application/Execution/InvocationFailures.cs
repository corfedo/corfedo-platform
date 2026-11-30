using Corfedo.Contracts.Execution;
using Xunit;

namespace Corfedo.Testing.Application.Execution;

/// <summary>The failures callers see when a destination fails unexpectedly.</summary>
public static class InvocationFailures
{
    /// <summary>
    /// Awaits an invocation that fails with the invoker's internal failure, whose cause is a <typeparamref name="TCause"/>, and returns the cause.
    /// </summary>
    public static async Task<TCause> InternalAsync<TCause>(Func<Task> invocation) where TCause : Exception
    {
        var failure = await Assert.ThrowsAsync<OperationFailure>(invocation);
        Assert.Equal((FailureCode.Internal, "The destination failed."), (failure.Code, failure.Message));
        return Assert.IsType<TCause>(failure.InnerException);
    }
}
