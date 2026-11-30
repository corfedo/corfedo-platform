using Corfedo.Ai.Spending;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Tests.Spending;

[Trait("Category", "Unit")]
public sealed class CallPricingTests
{
    private static readonly AiModelPrice[] Tiered =
    [
        new() { FromInputTokens = 0, InputPerMillion = 3m, OutputPerMillion = 15m, CacheReadPerMillion = 0.3m, CacheWritePerMillion = 3.75m },
        new() { FromInputTokens = 200_000, InputPerMillion = 6m, OutputPerMillion = 22.5m, CacheReadPerMillion = 0.6m, CacheWritePerMillion = 7.5m }
    ];

    [Fact]
    public void The_tier_is_the_last_whose_threshold_the_total_input_reaches()
    {
        Assert.Equal(3m * 199_999 / 1_000_000 + 15m * 1000 / 1_000_000, CallPricing.Cost(Tiered, 199_999, 1000, null, null, null));
        Assert.Equal(6m * 200_000 / 1_000_000 + 22.5m * 1000 / 1_000_000, CallPricing.Cost(Tiered, 200_000, 1000, null, null, null));
    }

    // Cache reads and writes are part of the total input, reasoning part of the output.
    [Fact]
    public void Cache_and_reasoning_tokens_are_priced_within_the_input_and_output()
    {
        var cost = CallPricing.Cost(Tiered, 10_000, 2_000, cacheReadTokens: 6_000, cacheWriteTokens: 1_000, reasoningTokens: 500);
        Assert.Equal((3_000 * 3m + 6_000 * 0.3m + 1_000 * 3.75m + 2_000 * 15m) / 1_000_000, cost);
    }

    [Fact]
    public void A_zero_cache_or_reasoning_rate_falls_back_to_the_input_or_output_rate()
    {
        AiModelPrice[] flat = [new() { FromInputTokens = 0, InputPerMillion = 2m, OutputPerMillion = 8m }];
        Assert.Equal((10_000 * 2m + 4_000 * 8m) / 1_000_000, CallPricing.Cost(flat, 10_000, 4_000, 5_000, 2_000, 3_000));
        AiModelPrice[] reasoning = [new() { FromInputTokens = 0, InputPerMillion = 2m, OutputPerMillion = 8m, ReasoningPerMillion = 10m }];
        Assert.Equal((10_000 * 2m + 1_000 * 8m + 3_000 * 10m) / 1_000_000, CallPricing.Cost(reasoning, 10_000, 4_000, null, null, 3_000));
    }

    [Fact]
    public void Costs_round_half_away_from_zero_and_estimates_round_up_to_eight_decimals()
    {
        AiModelPrice[] price = [new() { FromInputTokens = 0, InputPerMillion = 0.15m, OutputPerMillion = 0.6m }];
        Assert.Equal(0.00000015m, CallPricing.Cost(price, 1, 0, null, null, null));
        AiModelPrice[] small = [new() { FromInputTokens = 0, InputPerMillion = 0.005m, OutputPerMillion = 0.005m }];
        Assert.Equal(0.00000001m, CallPricing.Cost(small, 1, 1, null, null, null));
        AiModelPrice[] smaller = [new() { FromInputTokens = 0, InputPerMillion = 0.004m, OutputPerMillion = 0.004m }];
        Assert.Equal(0m, CallPricing.Cost(smaller, 1, 0, null, null, null));
        Assert.Equal(0.00000001m, CallPricing.Estimate(smaller, 1, 0));
    }

    [Fact]
    public void Unknown_usage_or_a_model_without_prices_has_no_cost()
    {
        Assert.Null(CallPricing.Cost(Tiered, null, 100, null, null, null));
        Assert.Null(CallPricing.Cost(Tiered, 100, null, null, null, null));
        Assert.Null(CallPricing.Cost([], 100, 100, null, null, null));
        Assert.Equal(0m, CallPricing.Estimate([], 100, 100));
    }

    // Cheaper higher tiers and cache rates above the input rate stay covered.
    [Fact]
    public void The_estimate_covers_any_usage_within_it()
    {
        AiModelPrice[] unusual =
        [
            new() { FromInputTokens = 0, InputPerMillion = 4m, OutputPerMillion = 12m, CacheReadPerMillion = 5m, ReasoningPerMillion = 20m },
            new() { FromInputTokens = 50_000, InputPerMillion = 1m, OutputPerMillion = 2m, CacheWritePerMillion = 9m }
        ];
        var random = new Random(7);
        foreach (var tiers in new[] { Tiered, unusual })
            for (var sample = 0; sample < 2_000; sample++)
            {
                long estimatedInput = random.Next(1, 400_000);
                var maximumOutput = random.Next(1, 64_000);
                var estimate = CallPricing.Estimate(tiers, estimatedInput, maximumOutput);
                long input = random.NextInt64(0, estimatedInput + 1);
                long output = random.Next(0, maximumOutput + 1);
                long read = random.NextInt64(0, input + 1), written = random.NextInt64(0, input - read + 1), reasoning = random.NextInt64(0, output + 1);
                Assert.True(CallPricing.Cost(tiers, input, output, read, written, reasoning) <= estimate);
            }
    }
}
