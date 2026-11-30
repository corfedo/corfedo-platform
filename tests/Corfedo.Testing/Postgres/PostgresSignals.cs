using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Work;
using Corfedo.Work.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Corfedo.Testing.Postgres;

/// <summary>One process's Corfedo Work signals over PostgreSQL on the platform's channel, as a process without a Work store composes them.</summary>
public sealed class PostgresSignals : IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly ServiceProvider _services;

    public PostgresSignals(string connectionString)
    {
        _dataSource = NpgsqlDataSource.Create(connectionString);
        _services = new ServiceCollection().AddPostgreSqlSignals(_dataSource, DurableWork.Schema).BuildServiceProvider();
        Signals = _services.GetRequiredService<IWorkSignals>();
        ChangeFeed = new(Signals);
    }

    public IWorkSignals Signals { get; }

    /// <summary>The change feed signals a product context of this process sends.</summary>
    public ChangeFeedSignals ChangeFeed { get; }

    /// <summary>A system context whose saves signal the change feed rows they add, as a process's product contexts do.</summary>
    public CorfedoDbContext SystemDb(string connectionString) =>
        new(ChangeFeed.Apply(ProductDatabaseOptions.Create(connectionString)), new() { Kind = DatabaseAccessKind.System });

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _dataSource.DisposeAsync();
    }
}
