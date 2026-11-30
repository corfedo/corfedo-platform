using Corfedo.Data.DesignTime;
using Npgsql;

namespace Corfedo.Data.Tests.DesignTime;

[Trait("Category", "Unit")]
public sealed class ProductDatabaseOptionsTests
{
    // Product contexts prepare repeated statements unless the configured connection string decides otherwise.
    [Theory]
    [InlineData("Host=db;Database=corfedo;Username=app;Password=secret", ProductDatabaseOptions.MaxAutoPrepare)]
    [InlineData("Host=db;Database=corfedo;Max Auto Prepare=0", 0)]
    [InlineData("Host=db;Database=corfedo;max auto prepare=8", 8)]
    [InlineData("Host=db;Database=corfedo;MaxAutoPrepare=16", 16)]
    public void Auto_prepare_defaults_on_and_keeps_an_explicit_setting(string configured, int expected)
    {
        var applied = new NpgsqlConnectionStringBuilder(ProductDatabaseOptions.ConnectionString(configured));
        var original = new NpgsqlConnectionStringBuilder(configured);
        Assert.Equal(expected, applied.MaxAutoPrepare);
        Assert.Equal((original.Host, original.Database, original.Username, original.Password, original.AutoPrepareMinUsages),
            (applied.Host, applied.Database, applied.Username, applied.Password, applied.AutoPrepareMinUsages));
    }
}
