using Corfedo.Contracts.Configuration;

namespace Corfedo.Ai.Context;

/// <summary>
/// Context bounds that run starts and the agent executor share: the most estimated input tokens a request holds, and the high and low
/// watermarks of replayed conversation history as percentages of a run's context threshold.
/// </summary>
public sealed record ContextLimits : ISettings
{
    public static string Section => "Ai:Context";

    public int MaximumRequestTokens { get; init; } = 300_000;
    public int HistoryHighPercent { get; init; } = 40;
    public int HistoryLowPercent { get; init; } = 25;

    /// <summary>
    /// The estimated input tokens beyond which an instance starts a new segment: <paramref name="percent"/> of the context window, at most
    /// <see cref="MaximumRequestTokens"/>, and never more than the window leaves after the call's maximum output.
    /// </summary>
    public long Threshold(int contextWindow, int percent, int maximumOutput) =>
        Math.Min(Math.Min((long)contextWindow * percent / 100, MaximumRequestTokens), contextWindow - (long)maximumOutput);

    public void Validate()
    {
        if (MaximumRequestTokens < 1000 || HistoryLowPercent < 0 || HistoryLowPercent > HistoryHighPercent || HistoryHighPercent > 90)
            throw new InvalidOperationException(
                "AI context limits need a request maximum of at least 1,000 tokens and history watermarks with the low one not above the high one and at most 90%.");
    }
}
