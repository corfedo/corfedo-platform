using Corfedo.Data.Entities.OAuth;
using Corfedo.Identity.ApiKeys;

namespace Corfedo.Identity.Tests.ApiKeys;

[Trait("Category", "Unit")]
public sealed class ApiKeyLimitsTests
{
    [Theory]
    [InlineData(1, 3650, 1)]
    [InlineData(90, 365, 50)]
    public void Supported_lifetime_and_count_boundaries_are_valid(int lifetime, int maximum, int count) =>
        new ApiKeyLimits { PersonalDefaultLifetime = TimeSpan.FromDays(lifetime), PersonalMaximumLifetime = TimeSpan.FromDays(maximum), MaximumActiveKeysPerActor = count }.Validate();

    [Theory]
    [InlineData(0, 365, 50)]
    [InlineData(-1, 365, 50)]
    [InlineData(90, 0, 50)]
    [InlineData(91, 90, 50)]
    [InlineData(90, 3651, 50)]
    [InlineData(90, 365, 0)]
    public void Unsupported_lifetime_or_count_bounds_fail(int lifetime, int maximum, int count) =>
        Assert.Throws<InvalidOperationException>(() => new ApiKeyLimits
        { PersonalDefaultLifetime = TimeSpan.FromDays(lifetime), PersonalMaximumLifetime = TimeSpan.FromDays(maximum), MaximumActiveKeysPerActor = count }.Validate());

    [Fact]
    public void Shorter_tenant_maximum_also_bounds_the_default_lifetime()
    {
        var policy = ApiKeyPolicy.Effective(new(), new TenantClientPolicy { PersonalApiKeyMaxLifetimeSeconds = 86400 }, null);
        Assert.Equal(TimeSpan.FromDays(1), policy.PersonalDefaultLifetime);
        Assert.Equal(TimeSpan.FromDays(1), policy.PersonalMaximumLifetime);
        Assert.Null(policy.ServiceMaximumLifetime);
    }
}
