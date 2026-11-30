using Corfedo.Contracts.Execution;
using Npgsql;

namespace Corfedo.Runtime.Scheduling;

/// <summary>An exception that states whether a later attempt of the failed work may succeed, for <see cref="TransientFailures.Is"/>.</summary>
public interface ITransientFailure
{
    bool Transient { get; }
}

public static class TransientFailures
{
    /// <summary>
    /// A failure that a later attempt may not repeat: one that says so itself (<see cref="ITransientFailure"/>), a destination or the
    /// database unavailable or out of time, which includes a deadlock or serialization failure that the operation invoker reports as
    /// unavailable, a transient database error and a timeout.
    /// </summary>
    public static bool Is(Exception error) => error switch
    {
        ITransientFailure failure => failure.Transient,
        OperationFailure failure => failure.Code is FailureCode.Unavailable or FailureCode.DeadlineExceeded,
        NpgsqlException database => database.IsTransient,
        TimeoutException => true,
        _ => false
    };
}
