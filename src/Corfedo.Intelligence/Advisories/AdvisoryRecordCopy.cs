using Npgsql;
using NpgsqlTypes;

namespace Corfedo.Intelligence.Advisories;

/// <summary>
/// Writes normalized records and their child rows with binary COPY on the open transaction's connection. Tables are written
/// in reference order (records, links, affected entries, ranges, events, severities, references, CWEs) so the foreign keys
/// hold. The records must not exist; a listed record is written with no unlisting time.
/// </summary>
internal static class AdvisoryRecordCopy
{
    internal static async Task WriteAsync(NpgsqlConnection connection, IReadOnlyList<NormalizedAdvisory> advisories, CancellationToken cancellationToken)
    {
        if (advisories.Count == 0) return;
        await CopyAsync(connection, "advisory_records", """
            "OsvId", "Source", "SchemaVersion", "ModifiedNanos", "Modified", "Published", "Withdrawn", "UnlistedAt", "Summary", "Details",
            "Classification", "Severity", "SeverityBasis", "CvssV3Score", "CvssV3Vector", "CvssRating", "DatabaseSeverity", "ParserVersion"
            """, advisories.Select(x => x.Record), async (w, x, ct) =>
        {
            await w.WriteAsync(x.OsvId, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync((short)x.Source, NpgsqlDbType.Smallint, ct);
            await w.WriteAsync(x.SchemaVersion, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.ModifiedNanos, NpgsqlDbType.Bigint, ct);
            await w.WriteAsync(x.Modified, NpgsqlDbType.TimestampTz, ct);
            await w.WriteAsync(x.Published, NpgsqlDbType.TimestampTz, ct);
            await w.WriteAsync(x.Withdrawn, NpgsqlDbType.TimestampTz, ct);
            await w.WriteNullAsync(ct);
            await w.WriteAsync(x.Summary, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.Details, NpgsqlDbType.Text, ct);
            await w.WriteAsync((short)x.Classification, NpgsqlDbType.Smallint, ct);
            await w.WriteAsync((short)x.Severity, NpgsqlDbType.Smallint, ct);
            await w.WriteAsync((short)x.SeverityBasis, NpgsqlDbType.Smallint, ct);
            await w.WriteAsync(x.CvssV3Score, NpgsqlDbType.Numeric, ct);
            await w.WriteAsync(x.CvssV3Vector, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync((short?)x.CvssRating, NpgsqlDbType.Smallint, ct);
            await w.WriteAsync((short?)x.DatabaseSeverity, NpgsqlDbType.Smallint, ct);
            await w.WriteAsync(x.ParserVersion, NpgsqlDbType.Integer, ct);
        }, cancellationToken);
        await CopyAsync(connection, "advisory_record_links", "\"OsvId\", \"Kind\", \"Target\"", advisories.SelectMany(x => x.Links), async (w, x, ct) =>
        {
            await w.WriteAsync(x.OsvId, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync((short)x.Kind, NpgsqlDbType.Smallint, ct);
            await w.WriteAsync(x.Target, NpgsqlDbType.Varchar, ct);
        }, cancellationToken);
        await CopyAsync(connection, "advisory_affected", """
            "OsvId", "AffectedOrdinal", "OsvEcosystem", "EcosystemSuffix", "Ecosystem", "Name", "CanonicalName", "Purl", "Versions"
            """, advisories.SelectMany(x => x.Affected), async (w, x, ct) =>
        {
            await w.WriteAsync(x.OsvId, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.AffectedOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.OsvEcosystem, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.EcosystemSuffix, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync((int?)x.Ecosystem, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.Name, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.CanonicalName, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.Purl, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.Versions, NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
        }, cancellationToken);
        await CopyAsync(connection, "advisory_ranges", "\"OsvId\", \"AffectedOrdinal\", \"RangeOrdinal\", \"Type\", \"Repo\"",
            advisories.SelectMany(x => x.Ranges), async (w, x, ct) =>
        {
            await w.WriteAsync(x.OsvId, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.AffectedOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.RangeOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync((short)x.Type, NpgsqlDbType.Smallint, ct);
            await w.WriteAsync(x.Repo, NpgsqlDbType.Varchar, ct);
        }, cancellationToken);
        await CopyAsync(connection, "advisory_range_events", "\"OsvId\", \"AffectedOrdinal\", \"RangeOrdinal\", \"EventOrdinal\", \"Kind\", \"Value\"",
            advisories.SelectMany(x => x.Events), async (w, x, ct) =>
        {
            await w.WriteAsync(x.OsvId, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.AffectedOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.RangeOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.EventOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync((short)x.Kind, NpgsqlDbType.Smallint, ct);
            await w.WriteAsync(x.Value, NpgsqlDbType.Varchar, ct);
        }, cancellationToken);
        await CopyAsync(connection, "advisory_severities", "\"OsvId\", \"SeverityOrdinal\", \"AffectedOrdinal\", \"Type\", \"TypeText\", \"Score\", \"Source\"",
            advisories.SelectMany(x => x.Severities), async (w, x, ct) =>
        {
            await w.WriteAsync(x.OsvId, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.SeverityOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.AffectedOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync((short)x.Type, NpgsqlDbType.Smallint, ct);
            await w.WriteAsync(x.TypeText, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.Score, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.Source, NpgsqlDbType.Varchar, ct);
        }, cancellationToken);
        await CopyAsync(connection, "advisory_references", "\"OsvId\", \"ReferenceOrdinal\", \"Type\", \"Url\"", advisories.SelectMany(x => x.References),
            async (w, x, ct) =>
        {
            await w.WriteAsync(x.OsvId, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.ReferenceOrdinal, NpgsqlDbType.Integer, ct);
            await w.WriteAsync((short)x.Type, NpgsqlDbType.Smallint, ct);
            await w.WriteAsync(x.Url, NpgsqlDbType.Varchar, ct);
        }, cancellationToken);
        await CopyAsync(connection, "advisory_cwes", "\"OsvId\", \"CweId\"", advisories.SelectMany(x => x.Cwes), async (w, x, ct) =>
        {
            await w.WriteAsync(x.OsvId, NpgsqlDbType.Varchar, ct);
            await w.WriteAsync(x.CweId, NpgsqlDbType.Varchar, ct);
        }, cancellationToken);
    }

    private static async Task CopyAsync<T>(NpgsqlConnection connection, string table, string columns, IEnumerable<T> rows,
        Func<NpgsqlBinaryImporter, T, CancellationToken, Task> write, CancellationToken cancellationToken)
    {
        using var enumerator = rows.GetEnumerator();
        if (!enumerator.MoveNext()) return;
        await using var importer = await connection.BeginBinaryImportAsync($"COPY intelligence.{table} ({columns}) FROM STDIN (FORMAT BINARY)", cancellationToken);
        do
        {
            await importer.StartRowAsync(cancellationToken);
            await write(importer, enumerator.Current, cancellationToken);
        } while (enumerator.MoveNext());
        await importer.CompleteAsync(cancellationToken);
    }
}
