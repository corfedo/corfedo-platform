using Corfedo.Contracts.Configuration;

namespace Corfedo.Runtime.Persistence;

/// <summary>
/// The PostgreSQL connections one process may open (<c>Database:MaxConnections</c>). <see cref="DatabasePools"/> splits them between its
/// pools; the server's <c>max_connections</c> must cover the sum over every process and replica.
/// </summary>
public sealed record DatabaseBudgetOptions : ISettings
{
    public static string Section => "Database";

    public int MaxConnections { get; init; } = 80;

    public void Validate()
    {
        if (MaxConnections is < 1 or > 10_000)
            throw new InvalidOperationException("Database:MaxConnections must be between 1 and 10000.");
    }
}
