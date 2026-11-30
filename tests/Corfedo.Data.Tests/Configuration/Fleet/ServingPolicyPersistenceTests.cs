using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Data.Tests.Configuration.Fleet;

[Trait("Category", "Integration")]
public sealed class ServingPolicyPersistenceTests
{
    // PostgreSQL must reject out-of-range policy values even when a caller bypasses application validation.
    [Theory]
    [InlineData(0, 300, 1)][InlineData(4, 300, 1)]
    [InlineData(1, 29, 1)][InlineData(1, 3601, 1)][InlineData(1, 300, 0)]
    public async Task Database_enforces_policy_bounds(int replicas, int retention, long revision)
    {
        await using var f = await IdentityFixture.CreateAsync(); await using var db = f.SystemDb();
        var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE serving.policy SET "ReplicaCount" = {replicas}, "RetentionSeconds" = {retention}, "Revision" = {revision}
            """, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("serving_policy_bounds", error.ConstraintName);
        Assert.Equal(1, (await db.ServingPolicies.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision);
    }
}
