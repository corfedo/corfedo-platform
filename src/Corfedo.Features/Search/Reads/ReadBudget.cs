using Corfedo.Contracts.Configuration;
using Corfedo.Contracts.Search;
using Corfedo.Contracts.Execution;

namespace Corfedo.Features.Search.Reads;

public sealed record ReadExecutionOptions : ReadAdmissionLimits, ISettings
{
    public static string Section => "Search:Reads";

    // The deadline of a read that asks for none, and the longest one a read may ask for (a request's deadline or timeout: in search
    // text). The unary invocation lifetime must exceed the ceiling.
    public TimeSpan Deadline { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan MaximumDeadline { get; init; } = TimeSpan.FromSeconds(15);
    public ulong MaximumWorkUnits { get; init; } = 256UL * 1024 * 1024;
    public int ConcurrentGroups { get; init; } = 16;
    public int MaximumPageSize { get; init; } = CodeReadLimits.MaximumPageSize;
    public int MaximumSnippetBytes { get; init; } = CodeReadLimits.MaximumSnippetBytes;
    public int MaximumContentBytes { get; init; } = CodeReadLimits.MaximumContentBytes;
    public int MaximumFileBytes { get; init; } = CodeReadLimits.MaximumFileBytes;
    public override void Validate()
    {
        base.Validate();
        if (Deadline < TimeSpan.FromMilliseconds(1) || MaximumDeadline < Deadline || MaximumDeadline > TimeSpan.FromMilliseconds(CodeReadLimits.MaximumDeadlineMilliseconds)
            || MaximumWorkUnits is < 1 or > 4294967296 || ConcurrentGroups is < 1 or > 16
            || MaximumContentBytes is < 1 or > CodeReadLimits.MaximumContentBytes
            || MaximumPageSize is < 1 or > CodeReadLimits.MaximumPageSize
                || MaximumSnippetBytes is < 0 or > CodeReadLimits.MaximumSnippetBytes
                || MaximumFileBytes is < 1 or > CodeReadLimits.MaximumFileBytes)
            throw new InvalidOperationException("Gateway execution requires bounded deadlines, work and output sizes.");
    }
}

/// <summary>A request owns one monotonic deadline and work allowance across queueing, primary calls, retries and hydration.</summary>
public sealed class ReadBudget : IDisposable
{
    private readonly TimeProvider _clock;
    private readonly long _started;
    private readonly CancellationToken _caller;
    private readonly CancellationTokenSource _deadline;
    private readonly CancellationTokenSource _linked;
    private readonly Lock _gate = new();
    private ulong _remaining;
    public TimeSpan Duration { get; }
    public ulong MaximumWorkUnits { get; }
    public ulong RemainingWorkUnits { get { lock (_gate) return _remaining; } }
    public CancellationToken Token => _linked.Token;
    public TimeSpan Remaining => TimeSpan.FromTicks(Math.Max(0, (Duration - _clock.GetElapsedTime(_started)).Ticks));

    public ReadBudget(ReadExecutionOptions options, int? requestedMilliseconds, ulong? requestedWorkUnits,
        CancellationToken caller, TimeProvider? clock = null)
    {
        options.Validate();
        if (requestedMilliseconds is < 1 or > CodeReadLimits.MaximumDeadlineMilliseconds || requestedWorkUnits is < 1 or > 4294967296)
            throw new OperationFailure(FailureCode.InvalidArgument, "Read budgets must fit the engine deadline and work ceilings.");
        _clock = clock ?? TimeProvider.System;
        _started = _clock.GetTimestamp();
        _caller = caller;
        Duration = Deadline(options, requestedMilliseconds);
        MaximumWorkUnits = Math.Min(requestedWorkUnits ?? options.MaximumWorkUnits, options.MaximumWorkUnits);
        _remaining = MaximumWorkUnits;
        _deadline = new(Duration, _clock);
        _linked = CancellationTokenSource.CreateLinkedTokenSource(caller, _deadline.Token);
    }

    /// <summary>The requested deadline up to the configured ceiling, or the configured default.</summary>
    public static TimeSpan Deadline(ReadExecutionOptions options, int? requestedMilliseconds) =>
        requestedMilliseconds is { } milliseconds && TimeSpan.FromMilliseconds(milliseconds) is var requested
            ? requested < options.MaximumDeadline ? requested : options.MaximumDeadline
            : options.Deadline;

    public void Check()
    {
        _caller.ThrowIfCancellationRequested();
        if (_deadline.IsCancellationRequested || Remaining == TimeSpan.Zero)
            throw new OperationFailure(FailureCode.DeadlineExceeded, "The read deadline expired.");
    }

    public WorkAllocation Allocate(ulong units)
    {
        Check();
        lock (_gate)
        {
            if (units == 0 || units > _remaining) throw new OperationFailure(FailureCode.ResourceExhausted, "The read work allowance is exhausted.");
            _remaining -= units;
            return new(this, units);
        }
    }
    public WorkAllocation? AllocateRemaining(ulong maximum)
    {
        Check();
        lock (_gate)
        {
            var units = Math.Min(maximum, _remaining);
            if (units == 0) return null;
            _remaining -= units;
            return new(this, units);
        }
    }
    public void Dispose()
    {
        _linked.Dispose();
        _deadline.Dispose();
    }

    /// <summary>Uncertain or partial attempts keep their whole debit. Only a trustworthy bounded execution summary returns unused work.</summary>
    public sealed class WorkAllocation : IDisposable
    {
        private ReadBudget? _owner;
        public ulong Units { get; }
        internal WorkAllocation(ReadBudget owner, ulong units)
        {
            _owner = owner;
            Units = units;
        }
        public void Account(ulong used)
        {
            if (used > Units) throw new OperationFailure(FailureCode.Internal, "The engine execution summary exceeds its work allocation.");
            var owner = Interlocked.Exchange(ref _owner, null) ?? throw new InvalidOperationException("Work was already finalized.");
            lock (owner._gate) owner._remaining += Units - used;
        }
        public void Dispose() => Interlocked.Exchange(ref _owner, null);
    }
}
