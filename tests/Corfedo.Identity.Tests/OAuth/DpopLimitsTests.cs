using Corfedo.Identity.OAuth;

namespace Corfedo.Identity.Tests.OAuth;

[Trait("Category", "Unit")]
public sealed class DpopLimitsTests
{
    [Theory]
    [InlineData(10, 0, 1000)]
    [InlineData(300, 60, 10_000_000)]
    public void Supported_boundaries_are_valid(int age, int skew, int entries) =>
        new DpopLimits { ProofMaximumAge = TimeSpan.FromSeconds(age), ProofMaximumFutureSkew = TimeSpan.FromSeconds(skew), ResourceReplayCacheEntries = entries }.Validate();

    [Theory]
    [InlineData(9, 5, 1000)]
    [InlineData(301, 5, 1000)]
    [InlineData(60, -1, 1000)]
    [InlineData(60, 61, 1000)]
    [InlineData(60, 5, 999)]
    [InlineData(60, 5, 10_000_001)]
    public void Unsupported_replay_or_time_bounds_fail(int age, int skew, int entries) =>
        Assert.Throws<InvalidOperationException>(() => new DpopLimits
        { ProofMaximumAge = TimeSpan.FromSeconds(age), ProofMaximumFutureSkew = TimeSpan.FromSeconds(skew), ResourceReplayCacheEntries = entries }.Validate());
}
