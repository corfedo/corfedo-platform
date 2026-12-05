using System.Data.Common;
using Corfedo.Data.DesignTime;
using Npgsql;

namespace Corfedo.Runtime.Persistence;

/// <summary>
/// The PostgreSQL connection pools of a process and its connection budget (<see cref="DatabaseBudgetOptions"/>). Every pool is a data
/// source created here and nowhere else, and names its connections (Application Name), so <c>pg_stat_activity</c> shows which pool holds
/// each one; an Application Name set in the configured connection string wins. Connections outside the pools (startup checks, migration,
/// commands and dedicated listeners) come from <see cref="Unpooled"/>, so this type creates every data source and applies each login's
/// password file (<see cref="DatabaseLogin"/>).
/// <list type="bullet">
/// <item>Each composed part that opens connections of its own registers its share (<see cref="DatabaseShare"/>): Corfedo Work and its
/// signal listener, the authentication pool and the dedicated listeners. The product pool gets the rest of the budget, and every pool's
/// Maximum Pool Size is its share, so a process never opens more than the budget.</item>
/// <item>A process refuses to start when the product pool would get fewer than <see cref="MinimumProduct"/> connections, or when a
/// connection string sets its own pool size.</item>
/// </list>
/// A process creates each pool on first use and disposes it with the container.
/// </summary>
public sealed class DatabasePools : IAsyncDisposable
{
    public const string ProductName = "corfedo-product";
    public const string WorkName = "corfedo-work";
    public const string WorkListenerName = "corfedo-work-listener";
    public const string AuthenticationName = "corfedo-authentication";

    /// <summary>The fewest product connections a process starts with.</summary>
    public const int MinimumProduct = 8;

    /// <summary>The authentication pool's share: browser sign-in storage and engine authentication.</summary>
    public const int AuthenticationConnections = 4;

    private static readonly string[] PoolSizeKeys = ["maxpoolsize", "maximumpoolsize"];

    private readonly int _budget;
    private readonly Lazy<NpgsqlDataSource> _product;
    private readonly Lazy<NpgsqlDataSource> _work;
    private readonly Lazy<NpgsqlDataSource> _workListener;
    private readonly Lazy<NpgsqlDataSource> _authentication;

    public DatabasePools(DatabaseConnections connections, DatabaseBudgetOptions budget, IEnumerable<DatabaseShare> shares)
    {
        RejectPoolSize(connections.Corfedo.ConnectionString, "ConnectionStrings:Corfedo");
        if (connections.Authentication is { } authentication)
            RejectPoolSize(authentication.ConnectionString, "ConnectionStrings:Authentication");
        _budget = budget.MaxConnections;
        // A part composed by several components registers its share once per component; the largest counts once.
        Shares = shares.GroupBy(x => x.Name, StringComparer.Ordinal).Select(x => x.MaxBy(share => share.Connections)!)
            .OrderBy(x => x.Name, StringComparer.Ordinal).ToArray();
        ProductConnections = _budget - Shares.Sum(x => x.Connections);
        if (ProductConnections < MinimumProduct)
            throw new InvalidOperationException(
                $"Database:MaxConnections is {_budget}, which leaves {ProductConnections} product connections after {Others()}; this process needs at least {_budget - ProductConnections + MinimumProduct}.");
        _product = new(() => Create(connections.Corfedo,
            configured => Sized(ProductDatabaseOptions.ConnectionString(Named(configured, ProductName)), ProductConnections)));
        _work = new(() => Create(connections.Corfedo, configured => Sized(Named(configured, WorkName), Share(WorkName))));
        _workListener = new(() => Create(connections.Corfedo, configured => Sized(Named(configured, WorkListenerName), Share(WorkListenerName))));
        _authentication = new(() => Create(connections.RequireAuthentication(),
            configured => Sized(ProductDatabaseOptions.ConnectionString(Named(configured, AuthenticationName)), Share(AuthenticationName))));
    }

    /// <summary>The product pool's share: what the budget leaves after every registered share.</summary>
    public int ProductConnections { get; }

    /// <summary>The shares of the parts composed in this process, by name.</summary>
    public IReadOnlyList<DatabaseShare> Shares { get; }

    /// <summary>Product operations, handlers and jobs over the runtime credential, with prepared statements.</summary>
    public NpgsqlDataSource Product => _product.Value;

    /// <summary>Corfedo Work's store over the runtime credential.</summary>
    public NpgsqlDataSource Work => _work.Value;

    /// <summary>Corfedo Work's signal listener over the runtime credential: one session-level connection that listens for signals.</summary>
    public NpgsqlDataSource WorkListener => _workListener.Value;

    /// <summary>Browser sign-in storage and engine authentication over the authentication credential, shared by both.</summary>
    public NpgsqlDataSource Authentication => _authentication.Value;

    /// <summary>The split of the budget, as startup logs it.</summary>
    public override string ToString() => $"{_budget} = product {ProductConnections} + {Others()}";

    /// <summary>The connection string with the pool's name as its Application Name, unless the configuration sets one.</summary>
    public static string Named(string connectionString, string pool) => Sets(connectionString, ["applicationname"])
        ? connectionString : new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = pool }.ConnectionString;

    /// <summary>
    /// A data source of <paramref name="login"/> for connections outside the pools: the one-shot connections of startup checks, migration and
    /// commands, and a listener's dedicated connection. It never pools, so it keeps no connection once its connections are closed.
    /// <paramref name="shape"/> adapts the connection string to the use, such as its name, and <paramref name="sessionSetup"/>, when set, is
    /// the statement every connection runs when it opens, such as a session setting. The caller disposes the data source.
    /// </summary>
    public static NpgsqlDataSource Unpooled(DatabaseLogin login, Func<string, string>? shape = null, string? sessionSetup = null) => Create(login,
        configured => new NpgsqlConnectionStringBuilder(shape is null ? configured : shape(configured)) { Pooling = false }.ConnectionString, sessionSetup);

    private static NpgsqlDataSource Create(DatabaseLogin login, Func<string, string> shape, string? sessionSetup = null)
    {
        var builder = new NpgsqlDataSourceBuilder(shape(login.ConnectionString));
        login.UsePasswordFile(builder);
        if (sessionSetup is not null)
            builder.UsePhysicalConnectionInitializer(
                connection =>
                {
                    using var setup = new NpgsqlCommand(sessionSetup, connection);
                    setup.ExecuteNonQuery();
                },
                async connection =>
                {
                    await using var setup = new NpgsqlCommand(sessionSetup, connection);
                    await setup.ExecuteNonQueryAsync();
                });
        return builder.Build();
    }

    private string Others() => Shares.Count == 0 ? "no other share" : string.Join(" + ", Shares.Select(x => $"{x.Name} {x.Connections}"));

    private int Share(string name) => Shares.FirstOrDefault(x => x.Name == name)?.Connections
        ?? throw new InvalidOperationException($"The {name} pool is used without a share of the connection budget.");

    private static string Sized(string connectionString, int connections) =>
        new NpgsqlConnectionStringBuilder(connectionString) { MaxPoolSize = connections }.ConnectionString;

    private static void RejectPoolSize(string connectionString, string key)
    {
        if (Sets(connectionString, PoolSizeKeys))
            throw new InvalidOperationException($"{key} sets Maximum Pool Size; set Database:MaxConnections instead, which sizes every pool.");
    }

    private static bool Sets(string connectionString, string[] keys) =>
        new DbConnectionStringBuilder { ConnectionString = connectionString }.Keys.Cast<string>()
            .Any(key => keys.Contains(key.Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant()));

    public async ValueTask DisposeAsync()
    {
        foreach (var pool in new[] { _product, _work, _workListener, _authentication })
            if (pool.IsValueCreated)
                await pool.Value.DisposeAsync();
    }
}
