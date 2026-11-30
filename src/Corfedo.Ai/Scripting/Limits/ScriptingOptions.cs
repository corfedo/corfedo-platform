using Corfedo.Contracts.Configuration;

namespace Corfedo.Ai.Scripting.Limits;

/// <summary>
/// The limits of agent scripts. Each value may be lowered, not raised: the wall time stays below the 30-second unary invocation lifetime of
/// the script call, and the others bound the work one script may do in a shared process.
/// </summary>
public sealed record ScriptingOptions : ISettings
{
    public static string Section => "Ai:Scripting";

    public const int MaximumCodeBytes = 64 * 1024;

    public TimeSpan WallTime { get; init; } = TimeSpan.FromSeconds(25);
    // Bytes a script may allocate in total; memory it frees is not given back.
    public long AllocationBytes { get; init; } = 512L << 20;
    public uint ArrayLength { get; init; } = 10_000_000;
    public TimeSpan RegexTime { get; init; } = TimeSpan.FromSeconds(2);
    public int RecursionDepth { get; init; } = 1000;
    public int CallsPerScript { get; init; } = 1000;
    // Calls of one script at a time; their reads are admitted under the run's actor (Search:Reads per-actor places).
    public int CallConcurrency { get; init; } = 8;
    public int ResultBytes { get; init; } = 32 * 1024;
    public int ConsoleBytes { get; init; } = 8 * 1024;
    // Scripts running at once in this process; further scripts wait for a slot within their wall time.
    public int Concurrency { get; init; } = Math.Max(1, Environment.ProcessorCount / 2);
    // The live managed heap, as a percentage of the memory available to the process, above which every running script is stopped.
    public int LiveMemoryPercent { get; init; } = 60;

    public void Validate()
    {
        var defaults = new ScriptingOptions();
        if (WallTime <= TimeSpan.Zero || WallTime > defaults.WallTime || AllocationBytes < 1 << 20 || AllocationBytes > defaults.AllocationBytes
            || ArrayLength < 1 || ArrayLength > defaults.ArrayLength || RegexTime <= TimeSpan.Zero || RegexTime > defaults.RegexTime
            || RecursionDepth is < 1 or > 1000 || CallsPerScript is < 1 or > 1000 || CallConcurrency is < 1 or > 8 || ResultBytes is < 1024 or > 32 * 1024
            || ConsoleBytes is < 0 or > 8 * 1024 || Concurrency < 1 || LiveMemoryPercent is < 10 or > 95)
            throw new InvalidOperationException(
                "Ai:Scripting limits may be lowered, not raised above their defaults; the concurrency is positive and the live memory threshold is 10–95 percent.");
    }
}
