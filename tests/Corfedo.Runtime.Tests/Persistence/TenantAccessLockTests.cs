using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Persistence;

namespace Corfedo.Runtime.Tests.Persistence;

public sealed class TenantAccessLockTests
{
    private static readonly Guid Tenant = Guid.NewGuid();

    public static TheoryData<DatabaseAccessScope> MismatchedScopes => new()
    {
        new DatabaseAccessScope { Kind = DatabaseAccessKind.System },
        new DatabaseAccessScope { Kind = DatabaseAccessKind.System, TenantId = Guid.NewGuid() },
        new DatabaseAccessScope { Kind = DatabaseAccessKind.Tenant, TenantId = Guid.NewGuid(), ActorId = Guid.NewGuid() }
    };

    // The guard runs before any query, so the context needs no reachable database.
    [Theory]
    [MemberData(nameof(MismatchedScopes))]
    public async Task A_context_not_bound_to_the_locked_tenant_is_refused(DatabaseAccessScope scope)
    {
        await using var db = new CorfedoDbContext(ProductDatabaseOptions.Create("Host=unused.invalid"), scope);
        await Assert.ThrowsAsync<InvalidOperationException>(() => TenantAccessLock.AcquireAsync(db, Tenant, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => TenantAccessLock.AcquireSharedAsync(db, Tenant, CancellationToken.None));
    }
}
