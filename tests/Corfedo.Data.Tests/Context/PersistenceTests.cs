using Corfedo.Runtime.Audit;
using Corfedo.Testing.Postgres;
using Corfedo.Data.Configuration;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Execution;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Npgsql;

namespace Corfedo.Data.Tests.Context;

[Trait("Category", "Integration")]
public sealed class PersistenceTests : IAsyncLifetime
{
    private PostgresDatabase _database = null!;
    private readonly Guid _a = Guid.NewGuid(), _b = Guid.NewGuid(), _actor = Guid.NewGuid(), _group = Guid.NewGuid();
    public async ValueTask InitializeAsync()
    {
        _database = await PostgresDatabase.CreateAsync();
        await using var db = Open(DatabaseAccessKind.Migration);
        db.AddRange(new Tenant { TenantId = _a, Name = "A", Slug = "tenant-a" }, new Tenant { TenantId = _b, Name = "B", Slug = "tenant-b" },
            new Actor { ActorId = _actor }, new TenantMembership { TenantId = _a, ActorId = _actor },
            new TenantMembership { TenantId = _b, ActorId = _actor },
            new Group { GroupId = _group, TenantId = _a, Name = "A group" },
            new GroupMember { TenantId = _a, GroupId = _group, ActorId = _actor });
        await db.SaveChangesAsync();
    }
    public ValueTask DisposeAsync() => _database.DisposeAsync();
    private CorfedoDbContext Open(DatabaseAccessKind kind, Guid? tenant = null) =>
        new(ProductDatabaseOptions.Create(_database.ConnectionString), new() { Kind = kind, TenantId = tenant,
            ActorId = kind == DatabaseAccessKind.Migration ? null : _actor });

    [Fact]
    public async Task Filters_bind_to_copied_scope_and_one_cached_model_without_system_bypass()
    {
        var scope = new DatabaseAccessScope { Kind = DatabaseAccessKind.Tenant, TenantId = _a, ActorId = _actor };
        await using var a = new CorfedoDbContext(ProductDatabaseOptions.Create(_database.ConnectionString), scope);
        scope.TenantId = _b;
        await using var b = Open(DatabaseAccessKind.Tenant, _b);
        await using var system = Open(DatabaseAccessKind.System);
        await using var identity = Open(DatabaseAccessKind.Identity);
        Assert.Same(a.Model, b.Model); Assert.Same(a.Model, system.Model); Assert.Same(a.Model, identity.Model);
        Assert.Equal(_a, (await a.Tenants.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).TenantId);
        Assert.Equal(_b, (await b.Tenants.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).TenantId);
        Assert.Empty(await system.Tenants.ToListAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Empty(await identity.Memberships.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await a.Actors.ToListAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Single(await identity.Actors.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.All(a.Model.GetEntityTypes(), type => Assert.True(Enum.IsDefined(type.ClassificationOf())));
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public async Task Every_save_overload_rejects_foreign_insert(int overload)
    {
        await using var db = Open(DatabaseAccessKind.Tenant, _a);
        db.Groups.Add(new() { GroupId = Guid.NewGuid(), TenantId = _b, Name = "Forbidden" });
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            switch (overload)
            {
                case 0: db.SaveChanges(); break;
                case 1: db.SaveChanges(false); break;
                case 2: await db.SaveChangesAsync(TestContext.Current.CancellationToken); break;
                case 3: await db.SaveChangesAsync(false, TestContext.Current.CancellationToken); break;
            }
        });
    }

    [Fact]
    public async Task Detached_owner_forgery_cannot_update_a_foreign_row()
    {
        await using var db = Open(DatabaseAccessKind.Tenant, _b);
        db.Groups.Update(new() { GroupId = _group, TenantId = _b, Name = "Forged" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        await using var a = Open(DatabaseAccessKind.Tenant, _a);
        Assert.Equal("A group", (await a.Groups.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Name);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Loaded_row_cannot_rewrite_current_or_original_tenant(bool original)
    {
        await using var db = Open(DatabaseAccessKind.Tenant, _a);
        var group = await db.Groups.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        var owner = db.Entry(group).Property(x => x.TenantId);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            if (original) owner.OriginalValue = _b;
            else owner.CurrentValue = _b;
            group.Name = "Changed owner";
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        });
        await using var check = Open(DatabaseAccessKind.Tenant, _a);
        Assert.Equal("A group", (await check.Groups.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Name);
    }

    [Fact]
    public async Task Detached_owner_forgery_cannot_delete_a_foreign_row()
    {
        await using var db = Open(DatabaseAccessKind.Tenant, _b);
        db.Groups.Remove(new() { GroupId = _group, TenantId = _b, Name = "Forged" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        await using var check = Open(DatabaseAccessKind.Tenant, _a);
        Assert.Single(await check.Groups.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Tenant_relationships_are_enforced_by_PostgreSQL()
    {
        await using var db = Open(DatabaseAccessKind.Tenant, _b);
        db.GroupMembers.Add(new() { TenantId = _b, GroupId = _group, ActorId = _actor });
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }

    [Fact]
    public async Task Named_soft_deletion_filter_has_consistent_required_navigation_behavior()
    {
        await using var db = Open(DatabaseAccessKind.Tenant, _a);
        (await db.Groups.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).IsDeleted = true;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        Assert.Empty(await db.GroupMembers.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await db.GroupMembers.Include(x => x.Group).ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(await db.GroupMembers.IgnoreQueryFilters([CorfedoQueryFilters.SoftDeletion]).Include(x => x.Group).ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        await using var b = Open(DatabaseAccessKind.Tenant, _b);
        Assert.Empty(await b.GroupMembers.IgnoreQueryFilters([CorfedoQueryFilters.SoftDeletion]).ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Identity_scope_cannot_mutate_tenant_rows_and_audit_is_append_only()
    {
        await using var identity = Open(DatabaseAccessKind.Identity);
        identity.Groups.Add(new() { GroupId = Guid.NewGuid(), TenantId = _a, Name = "Forbidden" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => identity.SaveChangesAsync(TestContext.Current.CancellationToken));
        await using var db = Open(DatabaseAccessKind.Tenant, _a);
        new AuditLog(TimeProvider.System).Append(db, AuditSource.Worker(_actor, "test", _a), AuditActions.GroupCreated.For(AuditRef.Group(_group, "A group")));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        db.AuditEvents.Local.Single().SubjectLabel = "tampered";
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        db.ChangeTracker.Clear();
        db.Remove(await db.AuditEventReferences.SingleAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Migration_is_repeatable_and_excludes_framework_owned_DDL()
    {
        await using var db = Open(DatabaseAccessKind.Migration);
        await db.Database.MigrateAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(db.Database.GetMigrations(), await db.Database.GetAppliedMigrationsAsync(cancellationToken: TestContext.Current.CancellationToken));
        var design = db.GetService<IDesignTimeModel>().Model;
        // Frameworks own the DDL of their tables, except the OAuth framework tables, which the product migrations create.
        Assert.All(design.GetEntityTypes().Where(e => e.ClassificationOf() == PersistenceClassification.FrameworkOwned && e.GetSchema() != "oauth"),
            e => Assert.True(e.IsTableExcludedFromMigrations()));
        Assert.All(design.GetEntityTypes().Where(e => e.GetSchema() == "oauth"), e => Assert.False(e.IsTableExcludedFromMigrations()));
        await using var isolated = new CorfedoDbContextFactory().CreateDbContext([]);
        Assert.Equal(design.GetEntityTypes().Select(e => e.Name), isolated.GetService<IDesignTimeModel>().Model.GetEntityTypes().Select(e => e.Name));
    }

    [Theory]
    [InlineData(DatabaseAccessKind.Unspecified, false)]
    [InlineData((DatabaseAccessKind)999, false)]
    [InlineData(DatabaseAccessKind.Tenant, false)]
    [InlineData(DatabaseAccessKind.Identity, true)]
    [InlineData(DatabaseAccessKind.Migration, true)]
    public void Invalid_scopes_fail_closed(DatabaseAccessKind kind, bool tenant)
    {
        Assert.Throws<InvalidOperationException>(() => new CorfedoDbContext(ProductDatabaseOptions.Create(_database.ConnectionString),
            new() { Kind = kind, TenantId = tenant ? _a : null }));
    }
}
