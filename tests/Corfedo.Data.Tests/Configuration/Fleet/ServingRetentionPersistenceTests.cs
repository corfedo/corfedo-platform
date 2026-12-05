using Corfedo.Testing.Catalog;
using Corfedo.Testing.Identity;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Fleet;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Data.Tests.Configuration.Fleet;

[Trait("Category", "Integration")]
public sealed class ServingRetentionPersistenceTests
{
    // A retained build must belong to the publication's exact tenant and repository, even when both candidate rows exist.
    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task Database_rejects_retention_of_another_repository_or_tenant(bool otherTenant)
    {
        await using var f = await IdentityFixture.CreateAsync(); await using var db = f.SystemDb();
        var a = CatalogTestData.NewRepository(f.Tenant, "retained-a");
        var b = CatalogTestData.NewRepository(otherTenant ? f.OtherTenant : f.Tenant, "retained-b");
        db.AddRange(a, b); await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var first = Build(f, a.TenantId, a.RepositoryId); var other = Build(f, b.TenantId, b.RepositoryId);
        db.AddRange(first, other); await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        db.Add(new RepositoryPublication { TenantId = a.TenantId, RepositoryId = a.RepositoryId,
            TargetBuildId = first.BuildId, ServingBuildId = first.BuildId, ServingCommittedAt = DateTimeOffset.UtcNow, RetainedBuildId = other.BuildId, RetainUntil = DateTimeOffset.UtcNow.AddMinutes(5) });
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }

    private static IndexBuild Build(IdentityFixture f, Guid tenant, long repository) => new()
    {
        TenantId = tenant, RepositoryId = repository, BuildId = Guid.NewGuid(), Generation = 1, ConfigurationRevision = 1,
        RequestIdempotencyKey = Guid.NewGuid(), RequestedBy = f.Actor, RequestedAt = DateTimeOffset.UtcNow,
        SettingsHash = new byte[32], WorkspaceInputsHash = new byte[32], PolicyHash = new byte[32], PolicyRevision = 1, ArtifactFormat = 1, PinnedCommit = new string('a', 40)
    };
}
