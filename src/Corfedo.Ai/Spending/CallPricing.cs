using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Spending;

/// <summary>
/// Prices model calls from a model's schedule. The tier is the last whose threshold the call's total input reaches. Cache reads and cache
/// writes are part of the total input and reasoning tokens part of the output; a zero cache or reasoning rate means that the input or
/// output rate applies to them. Amounts have the money scale of the schema (eight decimal places).
/// </summary>
internal static class CallPricing
{
    private const int Scale = 8;
    private const decimal Million = 1_000_000m;

    /// <summary>The model's tiers on the connection, by ascending threshold; empty when the model has no price.</summary>
    public static Task<AiModelPrice[]> TiersAsync(CorfedoDbContext db, Guid connection, string model, CancellationToken cancellationToken) =>
        db.AiModelPrices.AsNoTracking().Where(x => x.ProviderConnectionId == connection && x.Model == model).OrderBy(x => x.FromInputTokens)
            .ToArrayAsync(cancellationToken);

    /// <summary>
    /// The conservative admission estimate, at least the cost of any usage within the estimated input and the call's maximum output: the
    /// input at the highest input, cache read or cache write rate, and the output at the highest output or reasoning rate, of the tiers up
    /// to the estimated input, rounded up. Zero for a model without prices.
    /// </summary>
    public static decimal Estimate(IReadOnlyList<AiModelPrice> tiers, long inputTokens, int outputTokens)
    {
        var applicable = tiers.Where(x => x.FromInputTokens <= inputTokens).ToArray();
        if (applicable.Length == 0) return 0;
        var input = applicable.Max(x => Math.Max(x.InputPerMillion, Math.Max(x.CacheReadPerMillion, x.CacheWritePerMillion)));
        var output = applicable.Max(x => Math.Max(x.OutputPerMillion, x.ReasoningPerMillion));
        return RoundUp((inputTokens * input + outputTokens * output) / Million);
    }

    /// <summary>The cost of reported usage, or null when the model has no price or the input or output tokens are unknown.</summary>
    public static decimal? Cost(IReadOnlyList<AiModelPrice> tiers, long? inputTokens, long? outputTokens, long? cacheReadTokens, long? cacheWriteTokens,
        long? reasoningTokens)
    {
        if (tiers.Count == 0 || inputTokens is not { } input || outputTokens is not { } output) return null;
        var tier = Tier(tiers, input);
        var read = Math.Min(cacheReadTokens ?? 0, input);
        var written = Math.Min(cacheWriteTokens ?? 0, input - read);
        var reasoning = Math.Min(reasoningTokens ?? 0, output);
        var amount = (input - read - written) * tier.InputPerMillion
            + read * Rate(tier.CacheReadPerMillion, tier.InputPerMillion)
            + written * Rate(tier.CacheWritePerMillion, tier.InputPerMillion)
            + (output - reasoning) * tier.OutputPerMillion
            + reasoning * Rate(tier.ReasoningPerMillion, tier.OutputPerMillion);
        return Math.Round(amount / Million, Scale, MidpointRounding.AwayFromZero);
    }

    private static AiModelPrice Tier(IReadOnlyList<AiModelPrice> tiers, long inputTokens) => tiers.Last(x => x.FromInputTokens <= inputTokens);

    private static decimal Rate(decimal rate, decimal fallback) => rate > 0 ? rate : fallback;

    private static decimal RoundUp(decimal amount) => Math.Round(amount, Scale, MidpointRounding.ToPositiveInfinity);
}
