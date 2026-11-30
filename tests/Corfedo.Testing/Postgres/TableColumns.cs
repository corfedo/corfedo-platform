using Microsoft.EntityFrameworkCore;

namespace Corfedo.Testing.Postgres;

/// <summary>
/// The columns an INSERT may write. A copy of whole rows must name them, since a generated column, such as a Corfedo Work lease source's
/// settlement marker, accepts only its default.
/// </summary>
public static class TableColumns
{
    /// <summary>
    /// The writable columns of the schema-qualified <paramref name="table"/> in table order, quoted and, with <paramref name="alias"/>, qualified
    /// by it.
    /// </summary>
    public static async Task<string> WritableAsync(DbContext db, string table, string? alias = null, CancellationToken cancellationToken = default)
    {
        var names = await db.Database.SqlQuery<string>($"""
            SELECT quote_ident(attname) AS "Value" FROM pg_attribute
            WHERE attrelid = {table}::regclass AND attnum > 0 AND NOT attisdropped AND attgenerated = '' ORDER BY attnum
            """).ToListAsync(cancellationToken);
        return string.Join(", ", names.Select(x => alias is null ? x : $"{alias}.{x}"));
    }
}
