using Corfedo.Data.DesignTime;
using Corfedo.Runtime.Persistence;
using Npgsql;

namespace Corfedo.Runtime.Tests.Persistence;

[Trait("Category", "Unit")]
public sealed class DatabasePoolsTests
{
    private const string Runtime = "Host=db;Database=corfedo;Username=app;Password=secret";
    private const string Authentication = "Host=db;Database=corfedo;Username=auth;Password=other";
    private const int WorkConnections = 16;
    private static readonly DatabaseShare Work = new(DatabasePools.WorkName, WorkConnections);
    private static readonly DatabaseShare WorkListener = new(DatabasePools.WorkListenerName, 1);
    private static readonly DatabaseShare SignIn = new(DatabasePools.AuthenticationName, DatabasePools.AuthenticationConnections);

    // Each pool names its connections unless the configured connection string names them itself.
    [Theory]
    [InlineData(Runtime, "corfedo-work")]
    [InlineData("Host=db;Database=corfedo;Application Name=ops", "ops")]
    [InlineData("Host=db;Database=corfedo;applicationname=ops", "ops")]
    public void A_pool_names_its_connections_and_keeps_an_explicit_name(string configured, string expected)
    {
        var applied = new NpgsqlConnectionStringBuilder(DatabasePools.Named(configured, DatabasePools.WorkName));
        var original = new NpgsqlConnectionStringBuilder(configured);
        Assert.Equal(expected, applied.ApplicationName);
        Assert.Equal((original.Host, original.Database, original.Username, original.Password), (applied.Host, applied.Database, applied.Username, applied.Password));
    }

    [Fact]
    public async Task Each_pool_uses_its_credential_name_and_share_and_product_pools_prepare_statements()
    {
        await using var pools = Pools(80, Work, WorkListener, SignIn, new("corfedo-listener", 28));
        var product = new NpgsqlConnectionStringBuilder(pools.Product.ConnectionString);
        var work = new NpgsqlConnectionStringBuilder(pools.Work.ConnectionString);
        var workListener = new NpgsqlConnectionStringBuilder(pools.WorkListener.ConnectionString);
        var authentication = new NpgsqlConnectionStringBuilder(pools.Authentication.ConnectionString);

        var productConnections = 80 - WorkConnections - 1 - DatabasePools.AuthenticationConnections - 28;
        Assert.Equal(productConnections, pools.ProductConnections);
        Assert.Equal(("app", DatabasePools.ProductName, ProductDatabaseOptions.MaxAutoPrepare, productConnections),
            (product.Username, product.ApplicationName, product.MaxAutoPrepare, product.MaxPoolSize));
        Assert.Equal(("app", DatabasePools.WorkName, 0, WorkConnections), (work.Username, work.ApplicationName, work.MaxAutoPrepare, work.MaxPoolSize));
        Assert.Equal(("app", DatabasePools.WorkListenerName, 0, 1),
            (workListener.Username, workListener.ApplicationName, workListener.MaxAutoPrepare, workListener.MaxPoolSize));
        Assert.Equal(("auth", DatabasePools.AuthenticationName, ProductDatabaseOptions.MaxAutoPrepare, DatabasePools.AuthenticationConnections),
            (authentication.Username, authentication.ApplicationName, authentication.MaxAutoPrepare, authentication.MaxPoolSize));
    }

    // Browser sign-in storage and engine authentication share the authentication pool instead of each opening one.
    [Fact]
    public async Task A_pool_is_created_once_per_process_and_a_share_registered_twice_counts_once()
    {
        await using var pools = Pools(80, Work, SignIn, SignIn);
        Assert.Same(pools.Authentication, pools.Authentication);
        Assert.Same(pools.Product, pools.Product);
        Assert.NotSame(pools.Product, pools.Work);
        Assert.Equal(80 - WorkConnections - DatabasePools.AuthenticationConnections, pools.ProductConnections);
        Assert.Equal($"80 = product {pools.ProductConnections} + {DatabasePools.AuthenticationName} {DatabasePools.AuthenticationConnections} + {DatabasePools.WorkName} {WorkConnections}",
            pools.ToString());
    }

    [Fact]
    public void A_budget_that_leaves_too_few_product_connections_refuses_to_start()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Pools(WorkConnections + DatabasePools.MinimumProduct - 1, Work));
        Assert.Contains($"needs at least {WorkConnections + DatabasePools.MinimumProduct}", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Runtime + ";Maximum Pool Size=50", Authentication)]
    [InlineData(Runtime, Authentication + ";MaxPoolSize=10")]
    public void A_connection_string_that_sizes_its_pool_refuses_to_start(string runtime, string authentication)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new DatabasePools(new() { Corfedo = new(runtime), Authentication = new(authentication) }, new(), []));
        Assert.Contains("set Database:MaxConnections instead", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pool_without_a_share_is_not_created()
    {
        await using var pools = Pools(80);
        Assert.Throws<InvalidOperationException>(() => pools.Work);
    }

    private static DatabasePools Pools(int budget, params DatabaseShare[] shares) =>
        new(new() { Corfedo = new(Runtime), Authentication = new(Authentication) }, new() { MaxConnections = budget }, shares);
}
