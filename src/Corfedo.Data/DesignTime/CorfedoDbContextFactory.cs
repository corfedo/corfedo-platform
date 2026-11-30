using Corfedo.Data.Context;
using System.Data.Common;
using Corfedo.Data.Execution;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Npgsql;

namespace Corfedo.Data.DesignTime;

public static class ProductDatabaseOptions
{
    // Statements a pooled connection runs repeatedly are prepared once on it, so cache misses and request paths skip parsing and
    // planning. Requires direct connections or a session-mode pooler.
    public const int MaxAutoPrepare = 64;

    public static DbContextOptions<CorfedoDbContext> Create(string connectionString) =>
        new DbContextOptionsBuilder<CorfedoDbContext>().UseNpgsql(ConnectionString(connectionString), Configure)
            .AddInterceptors(PreparedStatementRecovery.Instance).Options;

    /// <summary>Options over a pool of the process; the data source's connection string carries <see cref="ConnectionString"/>'s settings.</summary>
    public static DbContextOptions<CorfedoDbContext> Create(NpgsqlDataSource dataSource) =>
        new DbContextOptionsBuilder<CorfedoDbContext>().UseNpgsql(dataSource, Configure)
            .AddInterceptors(PreparedStatementRecovery.Instance).Options;

    private static void Configure(Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.NpgsqlDbContextOptionsBuilder options) =>
        options.SetPostgresVersion(18, 0).MigrationsHistoryTable("__EFMigrationsHistory", "system");

    // An explicit "Max Auto Prepare" in the configured connection string wins, including 0 to turn preparation off.
    public static string ConnectionString(string configured)
    {
        var explicitlySet = new DbConnectionStringBuilder { ConnectionString = configured }.Keys.Cast<string>()
            .Any(key => key.Replace(" ", "", StringComparison.Ordinal).Equals("MaxAutoPrepare", StringComparison.OrdinalIgnoreCase));
        return explicitlySet ? configured : new NpgsqlConnectionStringBuilder(configured) { MaxAutoPrepare = MaxAutoPrepare }.ConnectionString;
    }
}

public sealed class CorfedoDbContextFactory : IDesignTimeDbContextFactory<CorfedoDbContext>
{
    public CorfedoDbContext CreateDbContext(string[] args) => new(
        ProductDatabaseOptions.Create(Environment.GetEnvironmentVariable("CORFEDO_ConnectionStrings__Migration")
            ?? "Host=localhost;Database=corfedo;Username=corfedo_migrator"),
        new() { Kind = DatabaseAccessKind.Migration });
}
