using Corfedo.Data.Context;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Intelligence.Vulnerabilities;
using Corfedo.Runtime.Scheduling;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Corfedo.Intelligence.Advisories;

/// <summary>A record evaluated for a feed, with the key of the listing row that requested it.</summary>
public sealed record AdvisoryFetch
{
    public required OsvRecordOutcome Outcome { get; init; }
    public required long ListingNanos { get; init; }
}

/// <summary>One apply transaction of a feed: evaluated records, records the feed lists again and records it no longer lists.</summary>
public sealed record AdvisoryBatch
{
    public required string Feed { get; init; }
    public IReadOnlyList<AdvisoryFetch> Fetched { get; init; } = [];
    public IReadOnlyList<string> Relist { get; init; } = [];
    public IReadOnlyList<string> Unlist { get; init; } = [];
}

public sealed record AdvisoryBatchResult
{
    public int Applied { get; init; }
    public int Groups { get; init; }
}

/// <summary>
/// The apply transaction of advisory sync. Every change to a record, its listing state or its alias group commits through
/// it, so group revisions follow commit order.
/// </summary>
public static class AdvisoryApply
{
    // Serializes apply transactions of all feeds across the installation.
    public const long LockKey = 0x436F724F535631;

    /// <summary>
    /// Applies one batch under the installation advisory lock, the feed row and the job fence, in that order. A record
    /// replaces the stored one only when its key is greater, or equal with the stored record of an older parser version;
    /// its children are deleted and rewritten. Relisted records lose their unlisting time; a record no feed lists any more
    /// gets one. Alias groups of every touched record are regrouped and their revisions bumped in the same transaction.
    /// </summary>
    public static async Task<AdvisoryBatchResult> ApplyAsync(CorfedoDbContext db, JobOperations jobs, JobRun job, AdvisoryBatch batch,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        await ExecuteAsync(connection, "SELECT pg_advisory_xact_lock(@key)", cancellationToken, P("key", LockKey));
        if (await ScalarAsync<int?>(connection, """SELECT 1 FROM intelligence.advisory_feeds WHERE "Feed" = @feed FOR UPDATE""", cancellationToken,
                P("feed", batch.Feed)) is null)
            throw new InvalidOperationException($"Advisory feed {batch.Feed} has no checkpoint row.");
        await job.GuardAsync(db, cancellationToken);
        var now = await ScalarAsync<DateTime>(connection, "SELECT clock_timestamp()", cancellationToken);

        var candidates = batch.Fetched.Where(x => x.Outcome.Advisory is not null).ToArray();
        var stored = await StoredAsync(connection, [.. candidates.Select(x => x.Outcome.OsvId).Concat(batch.Relist)], cancellationToken);
        var applied = candidates.Where(x => !stored.TryGetValue(x.Outcome.OsvId, out var s)
            || x.Outcome.Advisory!.Record.ModifiedNanos > s.Nanos
            || x.Outcome.Advisory.Record.ModifiedNanos == s.Nanos && s.ParserVersion < AdvisoryCatalogue.ParserVersion)
            .Select(x => x.Outcome.Advisory!).ToArray();
        string[] appliedIds = [.. applied.Select(x => x.Record.OsvId)];

        var seeds = new HashSet<string>(appliedIds, StringComparer.Ordinal);
        seeds.UnionWith(await ListAsync<string>(connection, $"""
            SELECT "Target" FROM intelligence.advisory_record_links WHERE "OsvId" = ANY(@ids) AND "Kind" = {(short)AdvisoryLinkKind.Alias}
            """, cancellationToken, P("ids", appliedIds)));
        seeds.UnionWith(applied.SelectMany(x => x.Aliases));
        var removed = await ExecuteAsync(connection, """DELETE FROM intelligence.advisory_records WHERE "OsvId" = ANY(@ids)""", cancellationToken,
            P("ids", appliedIds));
        if (removed != appliedIds.Count(stored.ContainsKey)) throw new InvalidOperationException("Stored advisory records changed under the advisory lock.");
        await AdvisoryRecordCopy.WriteAsync(connection, applied, cancellationToken);

        // Entries: an applied record's key, the stored record's key when a fetched record did not replace it, or the listing
        // row's key for Excluded and Rejected records. Relisted records take the stored record's key.
        var appliedSet = appliedIds.ToHashSet(StringComparer.Ordinal);
        var entries = batch.Fetched.Select(x => x.Outcome.Advisory is { } advisory
                ? appliedSet.Contains(x.Outcome.OsvId)
                    ? (x.Outcome.OsvId, advisory.Record.ModifiedNanos, AdvisoryFeedOutcome.Applied, (string?)null, AdvisoryCatalogue.ParserVersion)
                    : (x.Outcome.OsvId, stored[x.Outcome.OsvId].Nanos, AdvisoryFeedOutcome.Applied, null, stored[x.Outcome.OsvId].ParserVersion)
                : (x.Outcome.OsvId, x.ListingNanos, x.Outcome.Outcome, x.Outcome.Code, AdvisoryCatalogue.ParserVersion))
            .Concat(batch.Relist.Select(id => stored.TryGetValue(id, out var s)
                ? (id, s.Nanos, AdvisoryFeedOutcome.Applied, (string?)null, s.ParserVersion)
                : throw new InvalidOperationException("A relisted advisory record is not stored.")))
            .ToArray();
        var written = await ExecuteAsync(connection, """
            INSERT INTO intelligence.advisory_feed_entries ("Feed", "OsvId", "ModifiedNanos", "Outcome", "Code", "ParserVersion")
            SELECT @feed, * FROM unnest(@ids, @keys, @outcomes, @codes, @versions)
            ON CONFLICT ("Feed", "OsvId") DO UPDATE SET "ModifiedNanos" = excluded."ModifiedNanos", "Outcome" = excluded."Outcome",
                "Code" = excluded."Code", "ParserVersion" = excluded."ParserVersion"
            """, cancellationToken, P("feed", batch.Feed), P("ids", entries.Select(x => x.Item1).ToArray()), P("keys", entries.Select(x => x.Item2).ToArray()),
            P("outcomes", entries.Select(x => (short)x.Item3).ToArray()), P("codes", entries.Select(x => x.Item4).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Varchar),
            P("versions", entries.Select(x => x.Item5).ToArray()));
        if (written != entries.Length) throw new InvalidOperationException("Advisory feed entries were not written.");

        seeds.UnionWith(await ListAsync<string>(connection, """
            UPDATE intelligence.advisory_records SET "UnlistedAt" = NULL WHERE "OsvId" = ANY(@ids) AND "UnlistedAt" IS NOT NULL RETURNING "OsvId"
            """, cancellationToken, P("ids", batch.Relist.ToArray())));
        if (batch.Unlist.Count > 0)
        {
            var deleted = await ExecuteAsync(connection, """
                DELETE FROM intelligence.advisory_feed_entries WHERE "Feed" = @feed AND "OsvId" = ANY(@ids)
                """, cancellationToken, P("feed", batch.Feed), P("ids", batch.Unlist.ToArray()));
            if (deleted != batch.Unlist.Count) throw new InvalidOperationException("Advisory feed entries changed outside their feed's run.");
            seeds.UnionWith(await ListAsync<string>(connection, """
                UPDATE intelligence.advisory_records r SET "UnlistedAt" = @now
                WHERE r."OsvId" = ANY(@ids) AND r."UnlistedAt" IS NULL
                    AND NOT EXISTS (SELECT 1 FROM intelligence.advisory_feed_entries e WHERE e."OsvId" = r."OsvId")
                RETURNING r."OsvId"
                """, cancellationToken, P("ids", batch.Unlist.ToArray()), P("now", now)));
        }

        var groups = await AdvisoryGrouping.RegroupAsync(connection, seeds, now, cancellationToken);
        // Changed groups are reconciled in every tenant; the periodic reconciliation finds them if this request is lost.
        if (groups > 0) await VulnerabilityAnalysis.RequestFanOutAsync(db, jobs, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Applied = applied.Length, Groups = groups };
    }

    private static async Task<Dictionary<string, (long Nanos, int ParserVersion)>> StoredAsync(NpgsqlConnection connection, string[] ids,
        CancellationToken cancellationToken)
    {
        var stored = new Dictionary<string, (long, int)>(StringComparer.Ordinal);
        await using var command = Command(connection, """
            SELECT "OsvId", "ModifiedNanos", "ParserVersion" FROM intelligence.advisory_records WHERE "OsvId" = ANY(@ids)
            """, P("ids", ids));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) stored[reader.GetString(0)] = (reader.GetInt64(1), reader.GetInt32(2));
        return stored;
    }

    internal static NpgsqlParameter P<T>(string name, T value) => new NpgsqlParameter<T>(name, value);
    internal static NpgsqlParameter P(string name, object? value, NpgsqlDbType type) => new(name, type) { Value = value ?? DBNull.Value };

    internal static NpgsqlCommand Command(NpgsqlConnection connection, string sql, params NpgsqlParameter[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        return command;
    }

    internal static async Task<int> ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken, params NpgsqlParameter[] parameters)
    {
        await using var command = Command(connection, sql, parameters);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static async Task<T?> ScalarAsync<T>(NpgsqlConnection connection, string sql, CancellationToken cancellationToken, params NpgsqlParameter[] parameters)
    {
        await using var command = Command(connection, sql, parameters);
        return await command.ExecuteScalarAsync(cancellationToken) is { } value and not DBNull ? (T)value : default;
    }

    internal static async Task<List<T>> ListAsync<T>(NpgsqlConnection connection, string sql, CancellationToken cancellationToken, params NpgsqlParameter[] parameters)
    {
        await using var command = Command(connection, sql, parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var values = new List<T>();
        while (await reader.ReadAsync(cancellationToken)) values.Add(reader.GetFieldValue<T>(0));
        return values;
    }
}
