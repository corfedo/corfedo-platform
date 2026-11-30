using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Corfedo.Testing.Postgres;

/// <summary>
/// Opens the product context's sessions on <paramref name="connection"/> instead of the configured runtime connection: a route to the same
/// database that a test observes by its application name or passes through a network fault, while Corfedo Work keeps the configured connection.
/// </summary>
public sealed class ProductSessionRoute(string connection) : DbConnectionInterceptor
{
    public override InterceptionResult ConnectionOpening(DbConnection opening, ConnectionEventData eventData, InterceptionResult result)
    {
        opening.ConnectionString = connection;
        return result;
    }

    public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection opening, ConnectionEventData eventData,
        InterceptionResult result, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(ConnectionOpening(opening, eventData, result));
}
