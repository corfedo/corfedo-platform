using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Corfedo.Contracts.Execution;

/// <summary>Channel-owned credential revalidation cancels a stream without exposing credentials to its destination.</summary>
public static class ChannelStream
{
    public static async IAsyncEnumerable<T> RunAsync<T>(InvocationAuthority admitted, InvocationLifetimeOptions limits, TimeProvider time,
        Func<CancellationToken, IAsyncEnumerable<T>> dispatch, Func<CancellationToken, Task<bool>> revalidate,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        admitted.Validate();
        limits.Validate();
        var remaining = admitted.ValidUntil - time.GetUtcNow();
        if (remaining <= TimeSpan.Zero || remaining > limits.MaximumStreamLifetime + limits.ClockSkew)
            throw new OperationFailure(FailureCode.Unauthenticated, "Invalid stream lifetime.");
        using var deadline = new CancellationTokenSource(remaining, time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        ExceptionDispatchInfo? validationFailure = null;
        var validation = RevalidateAsync();
        try
        {
            await using var reader = dispatch(stop.Token).GetAsyncEnumerator(stop.Token);
            while (true)
            {
                bool next;
                try
                {
                    next = await reader.MoveNextAsync();
                }
                catch (Exception) when (validationFailure is not null)
                {
                    validationFailure.Throw();
                    throw;
                }

                validationFailure?.Throw();
                stop.Token.ThrowIfCancellationRequested();
                if (time.GetUtcNow() >= admitted.ValidUntil)
                    throw new OperationFailure(FailureCode.DeadlineExceeded, "The stream exceeded its admitted lifetime.");
                if (!next) break;
                yield return reader.Current;
            }
        }
        finally
        {
            await stop.CancelAsync();
            await validation;
        }

        async Task RevalidateAsync()
        {
            using var timer = new PeriodicTimer(limits.StreamRevalidationCadence, time);
            try
            {
                while (await timer.WaitForNextTickAsync(stop.Token))
                    if (!await revalidate(stop.Token))
                        throw new OperationFailure(FailureCode.Unauthenticated, "The stream credential is no longer current.");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception error)
            {
                validationFailure = ExceptionDispatchInfo.Capture(error);
                await stop.CancelAsync();
            }
        }
    }
}
