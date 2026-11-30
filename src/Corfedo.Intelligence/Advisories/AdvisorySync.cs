using System.Diagnostics;
using System.IO.Compression;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Runtime.Scheduling;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using static Corfedo.Intelligence.Advisories.AdvisoryApply;

namespace Corfedo.Intelligence.Advisories;

public sealed record SyncOsvAdvisories;

public sealed record SyncOsvFeed
{
    public required string Feed { get; init; }
}

/// <summary>Bounds of one feed run.</summary>
public sealed record AdvisorySyncLimits
{
    // One apply transaction holds at most this many records and this much record JSON.
    public int BatchRecords { get; init; } = 500;
    public int BatchBytes { get; init; } = 8 * 1024 * 1024;
    // Fetch sets up to this size are fetched record by record; larger ones, first imports and parser changes read the archive.
    public int IndividualFetchLimit { get; init; } = 2000;
    public int FetchParallelism { get; init; } = 8;
}

public enum AdvisoryFeedState { Disabled, Importing, Failing, Current }

/// <summary>A feed's health: its state, the age of its data (LastCompletedAt) and the rows that reduce its coverage.</summary>
public sealed record AdvisoryFeedStatus
{
    public required string Feed { get; init; }
    public required AdvisoryFeedState State { get; init; }
    public DateTimeOffset? LastCompletedAt { get; init; }
    public int Listed { get; init; }
    public int Pending { get; init; }
    public int Excluded { get; init; }
    public int Rejected { get; init; }
    public string? LastError { get; init; }
}

/// <summary>
/// Synchronization of the public OSV export. A periodic dispatcher requests one coalesced run per enabled feed; each run
/// compares the feed's complete listing with its entries and applies the difference in bounded, serialized transactions.
/// No request carries tenant data.
/// </summary>
public static class AdvisorySync
{
    public const string InvalidListing = "invalid_listing";
    public const string ListingShrunk = "listing_shrunk";
    public const string FetchFailures = "fetch_failures";
    public const string InvalidArchive = "invalid_archive";

    public static readonly JobDefinition<SyncOsvAdvisories> Definition = JobDefinition.Create<SyncOsvAdvisories>("advisories.osv-sync");
    // One outstanding job per feed, merged by its merge key (FeedKey).
    public static readonly JobDefinition<SyncOsvFeed> FeedDefinition = JobDefinition.Create<SyncOsvFeed>("advisories.osv-feed", policy: new()
    {
        Attempts = 5, Backoff = Backoff.Exponential(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(30))
    });

    public static string FeedKey(string feed) => $"feed:{feed}";

    public static bool Enabled(OsvSyncOptions options, string feed) =>
        options.Enabled && AdvisoryCatalogue.Feeds.ContainsKey(feed) && (options.Feeds is null || options.Feeds.Contains(feed, StringComparer.Ordinal));

    /// <summary>
    /// Every supported feed's status. A feed switched off by the operator is disabled; a feed whose last run ended with an
    /// error is failing; a feed with no completed run is importing; only the rest are current.
    /// </summary>
    public static async Task<IReadOnlyList<AdvisoryFeedStatus>> StatusAsync(CorfedoDbContext db, OsvSyncOptions options, CancellationToken cancellationToken)
    {
        var feeds = await db.AdvisoryFeeds.AsNoTracking().ToDictionaryAsync(x => x.Feed, StringComparer.Ordinal, cancellationToken);
        return [.. AdvisoryCatalogue.Feeds.Keys.Order(StringComparer.Ordinal).Select(name =>
        {
            var feed = feeds.GetValueOrDefault(name);
            var state = !Enabled(options, name) || feed is { Enabled: false } ? AdvisoryFeedState.Disabled
                : feed?.LastError is not null ? AdvisoryFeedState.Failing
                : feed?.LastCompletedAt is null ? AdvisoryFeedState.Importing : AdvisoryFeedState.Current;
            return new AdvisoryFeedStatus
            {
                Feed = name, State = state, LastCompletedAt = feed?.LastCompletedAt, Listed = feed?.ListedCount ?? 0, Pending = feed?.PendingCount ?? 0,
                Excluded = feed?.ExcludedCount ?? 0, Rejected = feed?.RejectedCount ?? 0, LastError = feed?.LastError
            };
        })];
    }
}

/// <summary>
/// The periodic dispatcher: records each supported feed's enabled flag from operator configuration and requests a run for
/// every enabled feed, in one transaction. With synchronization switched off it requests nothing.
/// </summary>
public sealed class OsvSyncExecutor(CorfedoDbContext db, OsvSyncOptions options, JobOperations jobs) : IJobHandler<SyncOsvAdvisories>
{
    public async ValueTask<JobDisposition> RunAsync(SyncOsvAdvisories args, JobRun run, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        foreach (var (feed, ecosystem) in AdvisoryCatalogue.Feeds.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var enabled = AdvisorySync.Enabled(options, feed);
            await AdvisoryApply.ExecuteAsync(connection, """
                INSERT INTO intelligence.advisory_feeds ("Feed", "Ecosystem", "Enabled", "ListedCount", "AppliedCount", "PendingCount", "ExcludedCount", "RejectedCount")
                VALUES (@feed, @ecosystem, @enabled, 0, 0, 0, 0, 0)
                ON CONFLICT ("Feed") DO UPDATE SET "Enabled" = excluded."Enabled", "Ecosystem" = excluded."Ecosystem"
                WHERE advisory_feeds."Enabled" <> excluded."Enabled" OR advisory_feeds."Ecosystem" <> excluded."Ecosystem"
                """, cancellationToken, P("feed", feed), P("ecosystem", (int)ecosystem), P("enabled", enabled));
            if (enabled) await jobs.RequestAsync(db.Database.WorkTransaction(), AdvisorySync.FeedDefinition, new() { Feed = feed },
                options: new() { MergeKey = AdvisorySync.FeedKey(feed) }, cancellationToken: cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return JobResult.Completed;
    }
}

/// <summary>
/// One feed run. With no transaction open it reads the listing and the feed's entries and computes the difference: records
/// to fetch (new, newer than their entry, or of an older parser version), records to relist (stored and current but new to
/// this feed) and entries to unlist. Small fetch sets are fetched record by record; first imports, large sets and parser
/// changes read the feed's archive. Every change commits through <see cref="AdvisoryApply"/> in bounded batches, and the
/// checkpoint records the listing, the watermark and the counts. Rows that could not be fetched stay pending for the next run.
/// </summary>
public sealed class OsvFeedExecutor(CorfedoDbContext db, OsvExportClient client, OsvSyncOptions options, AdvisorySyncLimits limits,
    JobOperations jobs, ILogger<OsvFeedExecutor> logger) : IJobHandler<SyncOsvFeed>
{
    public async ValueTask<JobDisposition> RunAsync(SyncOsvFeed args, JobRun run, CancellationToken cancellationToken)
    {
        if (!AdvisoryCatalogue.Feeds.ContainsKey(args.Feed)) return JobResult.Fail("unknown_feed");
        // A disabled feed keeps its entries and records; it reports its last synced state.
        if (!AdvisorySync.Enabled(options, args.Feed)) return JobResult.Completed;
        var feed = await db.AdvisoryFeeds.AsNoTracking().SingleOrDefaultAsync(x => x.Feed == args.Feed, cancellationToken);
        if (feed is not { Enabled: true }) return JobResult.Completed;
        var started = Stopwatch.GetTimestamp();
        var entries = await EntriesAsync(args.Feed, cancellationToken);

        // The inventory is needed while any row is pending or outdated, so the request is conditional only for a clean feed.
        var conditional = feed.ListingETag is not null && feed.PendingCount == 0 && feed.LastError is null
            && feed.ParserVersion == AdvisoryCatalogue.ParserVersion && entries.Values.All(x => x.ParserVersion == AdvisoryCatalogue.ParserVersion);
        OsvListing listing;
        try
        {
            listing = await client.GetListingAsync(args.Feed, conditional ? feed.ListingETag : null, cancellationToken);
        }
        catch (OsvExportException error)
        {
            return await FailAsync(run, args.Feed, error, cancellationToken);
        }
        if (listing.NotModified)
        {
            await CheckpointAsync(run, feed, null, null, cancellationToken);
            return JobResult.Completed;
        }
        if (Parse(listing) is not { } rows)
        {
            await RecordErrorAsync(run, args.Feed, AdvisorySync.InvalidListing, cancellationToken);
            return JobResult.Fail(AdvisorySync.InvalidListing);
        }

        var listed = rows.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        var stored = await StoredAsync([.. rows.Where(x => !entries.ContainsKey(x.Id)).Select(x => x.Id)], cancellationToken);
        var fetch = new List<(string Id, long Nanos)>();
        var relist = new List<string>();
        foreach (var row in rows)
        {
            if (entries.TryGetValue(row.Id, out var entry))
            {
                if (entry.Nanos < row.Nanos || entry.ParserVersion < AdvisoryCatalogue.ParserVersion) fetch.Add(row);
            }
            else if (stored.TryGetValue(row.Id, out var record) && record.Nanos >= row.Nanos && record.ParserVersion >= AdvisoryCatalogue.ParserVersion)
                relist.Add(row.Id);
            else fetch.Add(row);
        }
        var unlist = entries.Keys.Where(x => !listed.Contains(x)).Order(StringComparer.Ordinal).ToList();
        // A listing that drops more than a tenth of the entries is treated as damaged: nothing is unlisted.
        var shrunk = unlist.Count * 10L > entries.Count;
        if (shrunk) unlist.Clear();

        var archive = fetch.Count > limits.IndividualFetchLimit || entries.Count == 0 && fetch.Count > 0
            || entries.Values.Any(x => x.ParserVersion < AdvisoryCatalogue.ParserVersion);
        int failed;
        try
        {
            failed = archive ? await FetchArchiveAsync(run, args.Feed, fetch, cancellationToken)
                : await FetchRecordsAsync(run, args.Feed, fetch, cancellationToken);
        }
        catch (OsvExportException error)
        {
            return await FailAsync(run, args.Feed, error, cancellationToken);
        }
        catch (InvalidDataException)
        {
            await RecordErrorAsync(run, args.Feed, AdvisorySync.InvalidArchive, cancellationToken);
            return JobResult.Retry(TimeSpan.Zero, AdvisorySync.InvalidArchive);
        }
        foreach (var chunk in relist.Chunk(limits.BatchRecords))
            await AdvisoryApply.ApplyAsync(db, jobs, run, new() { Feed = args.Feed, Relist = chunk }, cancellationToken);
        foreach (var chunk in unlist.Chunk(limits.BatchRecords))
            await AdvisoryApply.ApplyAsync(db, jobs, run, new() { Feed = args.Feed, Unlist = chunk }, cancellationToken);

        // More than a tenth of the individual fetches failing ends the run for a retry; its committed batches stay.
        var retry = !archive && failed * 10L > fetch.Count;
        var runError = retry ? AdvisorySync.FetchFailures : shrunk ? AdvisorySync.ListingShrunk : null;
        var pending = await CheckpointAsync(run, feed, (listing, rows), runError, cancellationToken);
        logger.FeedSynchronized(args.Feed, rows.Count, fetch.Count, archive ? "archive" : "records", relist.Count, unlist.Count, failed, pending,
            (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return retry ? JobResult.Retry(TimeSpan.Zero, AdvisorySync.FetchFailures) : JobResult.Completed;
    }

    // Fetches records individually with bounded parallelism, applying each chunk before fetching the next. Returns the number
    // of rows that stay pending because their fetch failed.
    private async Task<int> FetchRecordsAsync(JobRun run, string feed, List<(string Id, long Nanos)> rows, CancellationToken cancellationToken)
    {
        var failed = 0;
        foreach (var chunk in rows.Chunk(limits.BatchRecords))
        {
            var results = new AdvisoryFetch?[chunk.Length];
            await Parallel.ForEachAsync(Enumerable.Range(0, chunk.Length),
                new ParallelOptions { MaxDegreeOfParallelism = limits.FetchParallelism, CancellationToken = cancellationToken }, async (i, ct) =>
                {
                    var row = chunk[i];
                    try
                    {
                        results[i] = new() { Outcome = OsvRecords.Evaluate(row.Id, await client.GetRecordAsync(feed, row.Id, ct)), ListingNanos = row.Nanos };
                    }
                    catch (OsvExportException error) when (error.Code == OsvExportException.TooLarge)
                    {
                        results[i] = new()
                        {
                            Outcome = new() { OsvId = row.Id, Outcome = AdvisoryFeedOutcome.Rejected, Code = OsvRecords.RecordBound }, ListingNanos = row.Nanos
                        };
                    }
                    catch (OsvExportException) { }
                });
            failed += results.Count(x => x is null);
            await ApplyBatchesAsync(run, feed, results.OfType<AdvisoryFetch>(), cancellationToken);
        }
        return failed;
    }

    // Downloads the archive to a per-feed file and applies its root records that are in the fetch set. Entries that are
    // missing, unreadable or older than their listing row stay pending and are fetched individually by a later run.
    private async Task<int> FetchArchiveAsync(JobRun run, string feed, List<(string Id, long Nanos)> rows, CancellationToken cancellationToken)
    {
        if (rows.Count == 0) return 0;
        var directory = options.TemporaryDirectory ?? Path.Combine(Path.GetTempPath(), "corfedo-osv");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, Uri.EscapeDataString(feed) + ".zip");
        await client.DownloadArchiveAsync(feed, path, cancellationToken);
        try
        {
            var wanted = rows.ToDictionary(x => x.Id, x => x.Nanos, StringComparer.Ordinal);
            using var zip = ZipFile.OpenRead(path);
            await ApplyBatchesAsync(run, feed, Read(zip, wanted), cancellationToken);
            return 0;
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static IEnumerable<AdvisoryFetch> Read(ZipArchive zip, Dictionary<string, long> wanted)
    {
        var buffer = new byte[OsvRecords.MaximumRecordBytes + 1];
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.Contains('/') || !entry.FullName.EndsWith(".json", StringComparison.Ordinal)) continue;
            var id = entry.FullName[..^".json".Length];
            if (!wanted.Remove(id, out var nanos)) continue;
            // The declared size is not trusted; at most one byte past the bound is decompressed.
            var length = 0;
            using (var stream = entry.Open())
                while (length < buffer.Length && stream.Read(buffer, length, buffer.Length - length) is var read and > 0) length += read;
            var outcome = OsvRecords.Evaluate(id, buffer.AsSpan(0, length));
            if (outcome.Code == OsvRecords.InvalidRecord) continue;
            yield return new() { Outcome = outcome, ListingNanos = nanos };
        }
    }

    // Groups records into batches bounded by count and JSON bytes and applies each in its own transaction.
    private async Task ApplyBatchesAsync(JobRun run, string feed, IEnumerable<AdvisoryFetch> fetched, CancellationToken cancellationToken)
    {
        var batch = new List<AdvisoryFetch>();
        var bytes = 0L;
        foreach (var item in fetched)
        {
            var size = item.Outcome.Advisory?.Bytes ?? 0;
            if (batch.Count > 0 && (batch.Count == limits.BatchRecords || bytes + size > limits.BatchBytes))
            {
                await AdvisoryApply.ApplyAsync(db, jobs, run, new() { Feed = feed, Fetched = batch }, cancellationToken);
                batch = [];
                bytes = 0;
            }
            batch.Add(item);
            bytes += size;
        }
        if (batch.Count > 0) await AdvisoryApply.ApplyAsync(db, jobs, run, new() { Feed = feed, Fetched = batch }, cancellationToken);
    }

    private static List<(string Id, long Nanos)>? Parse(OsvListing listing)
    {
        var rows = new List<(string Id, long Nanos)>(listing.Rows.Count);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (modified, id) in listing.Rows)
        {
            if (id.Length is 0 or > OsvRecords.MaximumIdLength || id.Any(char.IsControl) || !ids.Add(id) || !OsvTimestamps.TryParse(modified, out var nanos))
                return null;
            rows.Add((id, nanos));
        }
        return rows;
    }

    private async Task<Dictionary<string, (long Nanos, AdvisoryFeedOutcome Outcome, int ParserVersion)>> EntriesAsync(string feed, CancellationToken cancellationToken) =>
        await db.AdvisoryFeedEntries.AsNoTracking().Where(x => x.Feed == feed)
            .ToDictionaryAsync(x => x.OsvId, x => (x.ModifiedNanos, x.Outcome, x.ParserVersion), StringComparer.Ordinal, cancellationToken);

    private async Task<Dictionary<string, (long Nanos, int ParserVersion)>> StoredAsync(string[] ids, CancellationToken cancellationToken) =>
        ids.Length == 0 ? [] : await db.AdvisoryRecords.AsNoTracking().Where(x => ids.Contains(x.OsvId))
            .ToDictionaryAsync(x => x.OsvId, x => (x.ModifiedNanos, x.ParserVersion), StringComparer.Ordinal, cancellationToken);

    // Writes the checkpoint of a compared listing: its tag and generation, the watermark and the counts. Without a listing
    // (an unchanged conditional response) only the run times change. The watermark is the newest instant up to which every
    // listed row has a committed entry at or after its key.
    private async Task<int> CheckpointAsync(JobRun run, AdvisoryFeed feed, (OsvListing Listing, List<(string Id, long Nanos)> Rows)? compared,
        string? error, CancellationToken cancellationToken)
    {
        int listed = feed.ListedCount, applied = feed.AppliedCount, pending = feed.PendingCount, excluded = feed.ExcludedCount, rejected = feed.RejectedCount;
        long? through = feed.AppliedThroughNanos;
        if (compared is var (_, rows))
        {
            var entries = await EntriesAsync(feed.Feed, cancellationToken);
            listed = rows.Count;
            applied = pending = excluded = rejected = 0;
            long? oldestPending = null, newest = null;
            foreach (var row in rows)
            {
                newest = Math.Max(newest ?? long.MinValue, row.Nanos);
                if (!entries.TryGetValue(row.Id, out var entry) || entry.Nanos < row.Nanos || entry.ParserVersion < AdvisoryCatalogue.ParserVersion)
                {
                    pending++;
                    oldestPending = Math.Min(oldestPending ?? long.MaxValue, row.Nanos);
                    continue;
                }
                _ = entry.Outcome switch { AdvisoryFeedOutcome.Applied => applied++, AdvisoryFeedOutcome.Excluded => excluded++, _ => rejected++ };
            }
            through = oldestPending is { } oldest ? oldest - 1 : newest;
        }
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        await LockFeedAsync(connection, feed.Feed, cancellationToken);
        await run.GuardAsync(db, cancellationToken);
        var written = await AdvisoryApply.ExecuteAsync(connection, """
            UPDATE intelligence.advisory_feeds SET "ListingETag" = @etag, "ListingGeneration" = @generation, "AppliedThroughNanos" = @through,
                "AppliedThrough" = @throughAt, "ListedCount" = @listed, "AppliedCount" = @applied, "PendingCount" = @pending,
                "ExcludedCount" = @excluded, "RejectedCount" = @rejected, "LastRunAt" = clock_timestamp(),
                "LastCompletedAt" = CASE WHEN @error IS NULL THEN clock_timestamp() ELSE "LastCompletedAt" END, "LastError" = @error,
                "ParserVersion" = @version
            WHERE "Feed" = @feed
            """, cancellationToken, P("feed", feed.Feed), P("etag", compared?.Listing.ETag ?? feed.ListingETag, NpgsqlTypes.NpgsqlDbType.Varchar),
            P("generation", compared is { } c ? c.Listing.Generation : feed.ListingGeneration, NpgsqlTypes.NpgsqlDbType.Bigint),
            P("through", through, NpgsqlTypes.NpgsqlDbType.Bigint),
            P("throughAt", through is { } t ? OsvTimestamps.ToDateTimeOffset(t) : null, NpgsqlTypes.NpgsqlDbType.TimestampTz),
            P("listed", listed), P("applied", applied), P("pending", pending), P("excluded", excluded), P("rejected", rejected),
            P("error", error, NpgsqlTypes.NpgsqlDbType.Varchar), P("version", AdvisoryCatalogue.ParserVersion));
        if (written != 1) throw new InvalidOperationException($"Advisory feed {feed.Feed} has no checkpoint row.");
        await transaction.CommitAsync(cancellationToken);
        return pending;
    }

    private async Task<JobResult> FailAsync(JobRun run, string feed, OsvExportException error, CancellationToken cancellationToken)
    {
        await RecordErrorAsync(run, feed, error.Code, cancellationToken);
        return error.Retryable ? JobResult.Retry(TimeSpan.Zero, error.Code) : JobResult.Fail(error.Code);
    }

    // Records a run that ended with an error; the data, the listing tag and the watermark are unchanged.
    private async Task RecordErrorAsync(JobRun run, string feed, string error, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        await LockFeedAsync(connection, feed, cancellationToken);
        await run.GuardAsync(db, cancellationToken);
        await AdvisoryApply.ExecuteAsync(connection, """
            UPDATE intelligence.advisory_feeds SET "LastRunAt" = clock_timestamp(), "LastError" = @error WHERE "Feed" = @feed
            """, cancellationToken, P("feed", feed), P("error", error));
        await transaction.CommitAsync(cancellationToken);
        logger.FeedRunFailed(feed, error);
    }

    private static async Task LockFeedAsync(NpgsqlConnection connection, string feed, CancellationToken cancellationToken)
    {
        if (await ScalarAsync<int?>(connection, """SELECT 1 FROM intelligence.advisory_feeds WHERE "Feed" = @feed FOR UPDATE""", cancellationToken,
                P("feed", feed)) is null)
            throw new InvalidOperationException($"Advisory feed {feed} has no checkpoint row.");
    }
}

internal static partial class AdvisorySyncLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "OSV feed {Feed}: {Listed} listed, {Fetched} to fetch ({Mode}), {Relisted} relisted, {Unlisted} unlisted, {Failed} failed, {Pending} pending in {Elapsed} ms.")]
    internal static partial void FeedSynchronized(this ILogger logger, string feed, int listed, int fetched, string mode, int relisted,
        int unlisted, int failed, int pending, long elapsed);
    [LoggerMessage(Level = LogLevel.Warning, Message = "OSV feed {Feed} run ended with {Error}.")]
    internal static partial void FeedRunFailed(this ILogger logger, string feed, string error);
}
