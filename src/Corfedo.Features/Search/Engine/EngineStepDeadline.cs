namespace Corfedo.Features.Search.Engine;

/// <summary>
/// The engine step deadline of a search, usages, tally or declaration lookup call. It ends a response reserve before the call's
/// deadline, so a step that stops at it returns its answer before the call ends: 100 ms, or a quarter of the remaining time when that
/// is less.
/// </summary>
internal static class EngineStepDeadline
{
    internal static readonly TimeSpan MaximumResponseReserve = TimeSpan.FromMilliseconds(100);

    internal static TimeSpan ResponseReserve(TimeSpan remaining) => remaining / 4 < MaximumResponseReserve ? remaining / 4 : MaximumResponseReserve;

    // The step deadline in whole milliseconds of a call with the remaining time; null when less than one millisecond is left, and the
    // call is not sent.
    internal static uint? Milliseconds(TimeSpan remaining)
    {
        var milliseconds = Math.Floor((remaining - ResponseReserve(remaining)).TotalMilliseconds);
        return milliseconds < 1 ? null : (uint)Math.Min(milliseconds, uint.MaxValue);
    }
}
