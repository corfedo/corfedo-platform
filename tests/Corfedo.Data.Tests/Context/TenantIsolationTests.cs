using System.Linq.Expressions;
using Corfedo.Data.Configuration;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Execution;
using Corfedo.Testing.Integrations;
using Corfedo.Testing.Postgres;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Data.Tests.Context;

[Trait("Category", "Unit")]
public sealed class TenantIsolationModelTests
{
    [Fact]
    public void Every_tenant_owned_entity_filters_on_the_bound_tenant()
    {
        using var db = new CorfedoDbContext(ProductDatabaseOptions.Create("Host=localhost;Database=model"), new() { Kind = DatabaseAccessKind.Migration });
        var owned = db.Model.GetEntityTypes().Where(x => x.BaseType is null && x.ClassificationOf() == PersistenceClassification.TenantOwned).ToArray();
        Assert.NotEmpty(owned);
        Assert.All(owned, type =>
        {
            var filter = type.FindDeclaredQueryFilter(CorfedoQueryFilters.TenantIsolation)?.Expression;
            Assert.True(filter is not null, $"{type.ClrType.Name} has no {CorfedoQueryFilters.TenantIsolation} filter.");
            var deployment = type.FindAnnotation(PersistencePolicy.DeploymentRows)?.Value is true;
            Assert.True(deployment ? DeploymentRowsOrBoundTenant(filter) : BoundTenant(filter.Body, filter.Parameters[0]),
                $"{type.ClrType.Name}: {filter}");
        });
    }

    // x.TenantId == _tenantId
    private static bool BoundTenant(Expression body, ParameterExpression row) =>
        body is BinaryExpression { NodeType: ExpressionType.Equal } equal
        && Unwrap(equal.Left) is MemberExpression { Member.Name: "TenantId", Expression: var owner } && owner == row
        && Unwrap(equal.Right) is MemberExpression { Member.Name: "_tenantId", Expression: ConstantExpression or MemberExpression or ParameterExpression };

    // x.TenantId == null || x.TenantId == _tenantId
    private static bool DeploymentRowsOrBoundTenant(LambdaExpression filter) =>
        filter.Body is BinaryExpression { NodeType: ExpressionType.OrElse } either
        && either.Left is BinaryExpression { NodeType: ExpressionType.Equal } none
        && Unwrap(none.Left) is MemberExpression { Member.Name: "TenantId" } && Unwrap(none.Right) is ConstantExpression { Value: null }
        && BoundTenant(either.Right, filter.Parameters[0]);

    private static Expression Unwrap(Expression expression) =>
        expression is UnaryExpression { NodeType: ExpressionType.Convert } convert ? Unwrap(convert.Operand) : expression;
}

[Trait("Category", "Integration")]
public sealed class TenantIsolationTests : IAsyncLifetime
{
    private PostgresDatabase _database = null!;
    private readonly Guid _a = Guid.NewGuid(), _b = Guid.NewGuid(), _actor = Guid.NewGuid();
    private readonly Guid _appA = Guid.NewGuid(), _appB = Guid.NewGuid(), _deploymentApp = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _database = await PostgresDatabase.CreateAsync();
        await using var db = Open(DatabaseAccessKind.Migration);
        db.AddRange(new Tenant { TenantId = _a, Name = "A", Slug = "tenant-a" }, new Tenant { TenantId = _b, Name = "B", Slug = "tenant-b" },
            new Actor { ActorId = _actor }, new TenantMembership { TenantId = _a, ActorId = _actor }, new TenantMembership { TenantId = _b, ActorId = _actor },
            new Group { GroupId = Guid.NewGuid(), TenantId = _a, Name = "A group" }, new Group { GroupId = Guid.NewGuid(), TenantId = _b, Name = "B group" });
        db.AddSlackApp(new SlackApp { AppId = _appA, TenantId = _a }, "A app");
        db.AddSlackApp(new SlackApp { AppId = _appB, TenantId = _b }, "B app");
        db.AddSlackApp(new SlackApp { AppId = _deploymentApp, SlackAppId = "A0DEPLOY", ClientId = "1.2" }, "Deployment app");
        await db.SaveChangesAsync(Ct);
    }

    public ValueTask DisposeAsync() => _database.DisposeAsync();

    private CorfedoDbContext Open(DatabaseAccessKind kind, Guid? tenant = null) =>
        new(ProductDatabaseOptions.Create(_database.ConnectionString), new() { Kind = kind, TenantId = tenant,
            ActorId = kind is DatabaseAccessKind.Migration or DatabaseAccessKind.System ? null : _actor });

    [Fact]
    public async Task A_tenant_sees_its_own_and_the_deployment_apps()
    {
        await using var a = Open(DatabaseAccessKind.Tenant, _a);
        Assert.Equal(new[] { _appA, _deploymentApp }.Order(), (await a.IntegrationApps.Select(x => x.AppId).ToListAsync(Ct)).Order());
        Assert.Equal(new[] { _appA, _deploymentApp }.Order(), (await a.SlackApps.Select(x => x.AppId).ToListAsync(Ct)).Order());
        await using var unbound = Open(DatabaseAccessKind.System);
        Assert.Equal([_deploymentApp], await unbound.IntegrationApps.Select(x => x.AppId).ToListAsync(Ct));
        Assert.Equal([_deploymentApp], await unbound.SlackApps.Select(x => x.AppId).ToListAsync(Ct));
    }

    [Fact]
    public async Task Only_a_context_outside_a_tenant_reads_across_tenants()
    {
        await using var tenant = Open(DatabaseAccessKind.Tenant, _a);
        Assert.Throws<InvalidOperationException>(() => tenant.AcrossTenants(tenant.Groups));
        foreach (var (kind, bound) in new[] { (DatabaseAccessKind.System, (Guid?)null), (DatabaseAccessKind.System, _a), (DatabaseAccessKind.Identity, null) })
        {
            await using var db = Open(kind, bound);
            Assert.Equal(new[] { _a, _b }.Order(), (await db.AcrossTenants(db.Memberships).Select(x => x.TenantId).ToListAsync(Ct)).Order());
        }
    }

    [Fact]
    public async Task A_scope_selected_source_keeps_the_filter_of_a_bound_context()
    {
        Guid[] both = [.. new[] { _a, _b }.Order()];
        foreach (var (kind, bound, expected) in new[]
        {
            (DatabaseAccessKind.Tenant, (Guid?)_a, new[] { _a }), (DatabaseAccessKind.System, _b, [_b]),
            (DatabaseAccessKind.System, null, both), (DatabaseAccessKind.Identity, null, both)
        })
        {
            await using var db = Open(kind, bound);
            Assert.Equal(expected, (await db.InScope(db.Memberships).Select(x => x.TenantId).ToListAsync(Ct)).Order());
        }
    }

    [Fact]
    public async Task A_cached_cross_tenant_query_is_refused_for_a_tenant_context()
    {
        // The same shapes, compiled and cached by EF for the first context, are checked again for the next one.
        static IQueryable<Guid> Direct(CorfedoDbContext db) => db.AcrossTenants(db.Memberships).Select(x => x.TenantId);
        static IQueryable<Guid> Nested(CorfedoDbContext db) =>
            db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).Where(x => db.AcrossTenants(db.Groups).Any(g => g.Name != ""))
                .Select(x => x.ActorId);
        await using (var system = Open(DatabaseAccessKind.System))
        {
            Assert.Equal(2, (await Direct(system).ToListAsync(Ct)).Count);
            Assert.Single(await Nested(system).ToListAsync(Ct));
        }
        await using var tenant = Open(DatabaseAccessKind.Tenant, _a);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Direct(tenant).ToListAsync(Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Nested(tenant).ToListAsync(Ct));
    }

    private static readonly Func<CorfedoDbContext, Guid, CancellationToken, Task<TenantMembership?>> CompiledMembership =
        CorfedoDbContext.CompileAcrossTenants((CorfedoDbContext db, Guid tenant) => db.Memberships.AsNoTracking().Where(x => x.TenantId == tenant));

    [Fact]
    public async Task A_compiled_cross_tenant_query_is_refused_for_a_tenant_context()
    {
        await using (var identity = Open(DatabaseAccessKind.Identity))
            Assert.Equal(_b, (await CompiledMembership(identity, _b, Ct))?.TenantId);
        await using var tenant = Open(DatabaseAccessKind.Tenant, _a);
        await Assert.ThrowsAsync<InvalidOperationException>(() => CompiledMembership(tenant, _a, Ct));
    }
}
