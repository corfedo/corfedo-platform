using System.Net;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Intelligence.Advisories;
using Corfedo.Testing.Execution;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static Corfedo.Intelligence.Tests.Advisories.AdvisoryHarness;

namespace Corfedo.Intelligence.Tests.Advisories;

[Trait("Category", "Integration")]
public sealed class AdvisorySyncTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A first import of 5,000 records reads the archive and commits in transactions of at most the batch bound; no
    // transaction is open on the job's connection, or in any other session except the Corfedo Work test host's polling, while a request is made.
    [Fact]
    public async Task A_first_import_commits_bounded_batches_with_no_transaction_open_during_requests()
    {
        await using var h = await CreateAsync();
        for (var i = 0; i < 5000; i++) h.Export.Put("npm", OsvFixtures.Record($"MAL-2026-{i}", At(i % 600, ".5")));
        await using var db = h.Db();
        var observed = new List<long>();
        h.Export.OnRequest = _ =>
        {
            Assert.Null(db.Database.CurrentTransaction);
            using var probe = new NpgsqlConnection(h.Database.ConnectionString);
            probe.Open();
            using var command = new NpgsqlCommand("""
                SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND xact_start IS NOT NULL
                    AND application_name <> @host
                """, probe);
            command.Parameters.AddWithValue("host", TestJobs.ApplicationName);
            lock (observed) observed.Add((long)command.ExecuteScalar()!);
        };
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync("npm", context: db)).Kind);
        Assert.Equal([0L, 0L], observed);
        Assert.Equal(["npm/modified_id.csv", "npm/all.zip"], h.Export.Requests.Select(x => x.Path));

        await using var check = h.Db();
        var transactions = await check.Database.SqlQuery<long>($"""
            SELECT count(*) AS "Value" FROM intelligence.advisory_records GROUP BY xmin::text
            """).ToArrayAsync(Ct);
        Assert.Equal(10, transactions.Length);
        Assert.All(transactions, x => Assert.True(x <= h.Limits.BatchRecords));
        var feed = await h.FeedAsync("npm");
        Assert.Equal((5000, 5000, 0, Nanos(At(599, ".5")), (string?)null), (feed.ListedCount, feed.AppliedCount, feed.PendingCount, feed.AppliedThroughNanos!.Value, feed.LastError));
        Assert.Equal(5000, await check.AdvisoryGroups.CountAsync(Ct));
        await h.AssertInvariantsAsync();
    }

    // A failed record fetch leaves its row pending and the watermark below it while other records commit; the next request
    // is unconditional, fetches it, and the watermark advances.
    [Fact]
    public async Task A_failed_fetch_keeps_its_row_pending_and_holds_the_watermark()
    {
        await using var h = await CreateAsync();
        foreach (var i in new[] { 1, 2, 3 }) h.Export.Put("npm", OsvFixtures.Record($"GHSA-000{i}-aaaa-aaaa", At(i)));
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync("npm")).Kind);
        Assert.Equal(Nanos(At(3)), (await h.FeedAsync("npm")).AppliedThroughNanos);

        h.Export.Put("npm", OsvFixtures.Record("GHSA-0002-aaaa-aaaa", At(4)));
        h.Export.Put("npm", OsvFixtures.Record("GHSA-0003-aaaa-aaaa", At(5)));
        h.Export.Intercept = (path, _) => Task.FromResult(path == "npm/GHSA-0002-aaaa-aaaa.json" ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : null);
        var retried = await h.RunAsync("npm");
        Assert.Equal((JobResultKind.Retry, AdvisorySync.FetchFailures), (retried.Kind, retried.Code!));
        var feed = await h.FeedAsync("npm");
        Assert.Equal((1, Nanos(At(4)) - 1, AdvisorySync.FetchFailures), (feed.PendingCount, feed.AppliedThroughNanos!.Value, feed.LastError!));
        await using (var db = h.Db())
        {
            Assert.Equal(Nanos(At(5)), (await db.AdvisoryRecords.SingleAsync(x => x.OsvId == "GHSA-0003-aaaa-aaaa", Ct)).ModifiedNanos);
            Assert.Equal(Nanos(At(2)), (await db.AdvisoryRecords.SingleAsync(x => x.OsvId == "GHSA-0002-aaaa-aaaa", Ct)).ModifiedNanos);
        }
        Assert.Equal(AdvisoryFeedState.Failing, (await StatusAsync(h)).Single(x => x.Feed == "npm").State);

        h.Export.Intercept = null;
        h.Export.Requests.Clear();
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync("npm")).Kind);
        Assert.Equal([("npm/modified_id.csv", false), ("npm/GHSA-0002-aaaa-aaaa.json", false)], h.Export.Requests);
        feed = await h.FeedAsync("npm");
        Assert.Equal((0, Nanos(At(5)), (string?)null), (feed.PendingCount, feed.AppliedThroughNanos!.Value, feed.LastError));
        Assert.Equal(AdvisoryFeedState.Current, (await StatusAsync(h)).Single(x => x.Feed == "npm").State);

        // A clean feed asks conditionally and an unchanged listing ends the run.
        h.Export.Requests.Clear();
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync("npm")).Kind);
        Assert.Equal([("npm/modified_id.csv", true)], h.Export.Requests);
    }

    // A truncated archive or one with a wrong hash applies nothing; a truncated listing changes nothing.
    [Fact]
    public async Task Truncated_or_mismatched_downloads_change_nothing()
    {
        await using var h = await CreateAsync();
        foreach (var i in Enumerable.Range(1, 5)) h.Export.Put("npm", OsvFixtures.Record($"GHSA-000{i}-bbbb-bbbb", At(i)));
        var archive = h.Export.Archive("npm");
        var damaged = archive.ToArray(); damaged[^40] ^= 0xFF;
        foreach (var response in new Func<HttpResponseMessage>[] { () => FakeOsvExport.Object(archive[..^100], archive), () => FakeOsvExport.Object(damaged, archive) })
        {
            h.Export.Intercept = (path, _) => Task.FromResult(path == "npm/all.zip" ? response() : null);
            var result = await h.RunAsync("npm");
            Assert.Equal((JobResultKind.Retry, OsvExportException.InvalidResponse), (result.Kind, result.Code!));
            await using var db = h.Db();
            Assert.Equal((0, 0), (await db.AdvisoryRecords.CountAsync(Ct), await db.AdvisoryFeedEntries.CountAsync(Ct)));
            Assert.Empty(Directory.Exists(h.Options.TemporaryDirectory) ? Directory.GetFiles(h.Options.TemporaryDirectory!) : []);
        }

        h.Export.Intercept = null;
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync("npm")).Kind);
        var before = await h.FeedAsync("npm");
        h.Export.Put("npm", OsvFixtures.Record("GHSA-0001-bbbb-bbbb", At(10)));
        var listing = h.Export.Listing("npm");
        h.Export.Intercept = (path, _) => Task.FromResult(path == "npm/modified_id.csv" ? FakeOsvExport.Object(listing[..^10], listing) : null);
        Assert.Equal(JobResultKind.Retry, (await h.RunAsync("npm")).Kind);
        await using var check = h.Db();
        Assert.Equal(Nanos(At(1)), (await check.AdvisoryRecords.SingleAsync(x => x.OsvId == "GHSA-0001-bbbb-bbbb", Ct)).ModifiedNanos);
        var after = await h.FeedAsync("npm");
        Assert.Equal((before.ListingETag, before.AppliedThroughNanos, before.PendingCount), (after.ListingETag, after.AppliedThroughNanos, after.PendingCount));
    }

    // A 404 listing fails the run as feed_missing and timeouts retry.
    [Fact]
    public async Task Missing_feeds_fail_and_timeouts_retry()
    {
        await using var h = await CreateAsync();
        var missing = await h.RunAsync("Hex");
        Assert.Equal((JobResultKind.Fail, OsvExportException.FeedMissing), (missing.Kind, missing.Code!));
        Assert.Equal(OsvExportException.FeedMissing, (await h.FeedAsync("Hex")).LastError);
        h.Export.Put("Hex", OsvFixtures.Record("GHSA-hhhh-hhhh-hhhh", At(1), ecosystem: "Hex"));
        h.Export.Intercept = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; };
        var slow = await h.RunAsync("Hex");
        Assert.Equal((JobResultKind.Retry, OsvExportException.Unavailable), (slow.Kind, slow.Code!));
    }

    // A listing that drops more than a tenth of the entries unlists nothing and reports the feed failing; a smaller drop unlists.
    [Fact]
    public async Task A_listing_that_shrinks_by_more_than_a_tenth_unlists_nothing()
    {
        await using var h = await CreateAsync();
        foreach (var i in Enumerable.Range(10, 20)) h.Export.Put("npm", OsvFixtures.Record($"GHSA-00{i}-cccc-cccc", At(i)));
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync("npm")).Kind);
        foreach (var i in new[] { 10, 11, 12 }) h.Export.Remove("npm", $"GHSA-00{i}-cccc-cccc");
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync("npm")).Kind);
        await using (var db = h.Db())
        {
            Assert.Equal(20, await db.AdvisoryFeedEntries.CountAsync(Ct));
            Assert.False(await db.AdvisoryRecords.AnyAsync(x => x.UnlistedAt != null, Ct));
        }
        Assert.Equal(AdvisorySync.ListingShrunk, (await h.FeedAsync("npm")).LastError);
        Assert.Equal(AdvisoryFeedState.Failing, (await StatusAsync(h)).Single(x => x.Feed == "npm").State);

        h.Export.Put("npm", OsvFixtures.Record("GHSA-0012-cccc-cccc", At(12)));
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync("npm")).Kind);
        await using var check = h.Db();
        Assert.Equal(["GHSA-0010-cccc-cccc", "GHSA-0011-cccc-cccc"],
            (await check.AdvisoryRecords.Where(x => x.UnlistedAt != null).Select(x => x.OsvId).ToArrayAsync(Ct)).Order(StringComparer.Ordinal));
        Assert.Equal((18, (string?)null), (await check.AdvisoryFeedEntries.CountAsync(Ct), (await h.FeedAsync("npm")).LastError));
    }

    // Unlisting a group's last active member withdraws the group and bumps its revision; relisting reverses both without a fetch.
    [Fact]
    public async Task Unlisting_and_relisting_change_the_group_state()
    {
        await using var h = await CreateAsync();
        foreach (var i in Enumerable.Range(10, 12)) h.Export.Put("npm", OsvFixtures.Record($"GHSA-00{i}-dddd-dddd", At(i), [$"CVE-2026-00{i}"]));
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync("npm")).Kind);
        var listed = await h.GroupOfAsync("CVE-2026-0010");
        Assert.False(listed.Withdrawn);

        h.Export.Remove("npm", "GHSA-0010-dddd-dddd");
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync("npm")).Kind);
        var unlisted = await h.GroupOfAsync("CVE-2026-0010");
        Assert.True(unlisted.Withdrawn);
        Assert.True(unlisted.Revision > listed.Revision);
        await using (var db = h.Db())
            Assert.NotNull((await db.AdvisoryRecords.SingleAsync(x => x.OsvId == "GHSA-0010-dddd-dddd", Ct)).UnlistedAt);

        h.Export.Put("npm", OsvFixtures.Record("GHSA-0010-dddd-dddd", At(10), ["CVE-2026-0010"]));
        h.Export.Requests.Clear();
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync("npm")).Kind);
        Assert.Equal(["npm/modified_id.csv"], h.Export.Requests.Select(x => x.Path));
        var relisted = await h.GroupOfAsync("CVE-2026-0010");
        Assert.Equal((listed.GroupId, false), (relisted.GroupId, relisted.Withdrawn));
        Assert.True(relisted.Revision > unlisted.Revision);
        await h.AssertInvariantsAsync();
    }

    // Cancelling a run between batches and running again applies each record once and reaches the uninterrupted state.
    [Fact]
    public async Task A_run_killed_between_batches_resumes_without_reapplying()
    {
        await using var h = await CreateAsync();
        h.Limits = new() { BatchRecords = 10 };
        h.Export.Put("npm", OsvFixtures.Record("GHSA-9999-eeee-eeee", At(1)));
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync("npm")).Kind);
        foreach (var i in Enumerable.Range(10, 60)) h.Export.Put("npm", OsvFixtures.Record($"GHSA-00{i}-eeee-eeee", At(i), [$"CVE-2026-00{i}"]));

        using var kill = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var fetched = 0;
        h.Export.OnRequest = path => { if (path.EndsWith(".json", StringComparison.Ordinal) && Interlocked.Increment(ref fetched) == 25) kill.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.RunAsync("npm", kill.Token));
        h.Export.OnRequest = null;
        Dictionary<string, string> first;
        await using (var db = h.Db())
            first = (await db.Database.SqlQuery<Stamp>($"""SELECT "OsvId", xmin::text AS "Xmin" FROM intelligence.advisory_records""").ToArrayAsync(Ct))
                .ToDictionary(x => x.OsvId, x => x.Xmin);
        Assert.Equal(21, first.Count);

        Assert.Equal(JobResultKind.Completed, (await h.RunAsync("npm")).Kind);
        await using var check = h.Db();
        var stamps = (await check.Database.SqlQuery<Stamp>($"""SELECT "OsvId", xmin::text AS "Xmin" FROM intelligence.advisory_records""").ToArrayAsync(Ct))
            .ToDictionary(x => x.OsvId, x => x.Xmin);
        Assert.Equal(61, stamps.Count);
        Assert.All(first, x => Assert.Equal(x.Value, stamps[x.Key]));
        Assert.Equal((61, 0), ((await h.FeedAsync("npm")).AppliedCount, (await h.FeedAsync("npm")).PendingCount));
        Assert.Equal(61, await check.AdvisoryGroups.CountAsync(Ct));
        await h.AssertInvariantsAsync();
    }

    private sealed record Stamp(string OsvId, string Xmin);

    // A cached object older than the stored record is never applied; one newer than the stored record but older than its
    // listing row is applied and its row stays pending.
    [Fact]
    public async Task Stale_objects_never_replace_newer_records()
    {
        await using var h = await CreateAsync();
        h.Export.Put("npm", OsvFixtures.Record("GHSA-0001-ffff-ffff", At(20)));
        h.Export.Put("npm", OsvFixtures.Record("GHSA-0002-ffff-ffff", At(20)));
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync("npm")).Kind);

        h.Export.Put("npm", OsvFixtures.Record("GHSA-0001-ffff-ffff", At(10)), listed: At(30));
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync("npm")).Kind);
        await using (var db = h.Db())
            Assert.Equal(Nanos(At(20)), (await db.AdvisoryRecords.SingleAsync(x => x.OsvId == "GHSA-0001-ffff-ffff", Ct)).ModifiedNanos);
        Assert.Equal(1, (await h.FeedAsync("npm")).PendingCount);

        h.Export.Put("npm", OsvFixtures.Record("GHSA-0001-ffff-ffff", At(25)), listed: At(30));
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync("npm")).Kind);
        await using (var db = h.Db())
        {
            Assert.Equal(Nanos(At(25)), (await db.AdvisoryRecords.SingleAsync(x => x.OsvId == "GHSA-0001-ffff-ffff", Ct)).ModifiedNanos);
            Assert.Equal(Nanos(At(25)), (await db.AdvisoryFeedEntries.SingleAsync(x => x.OsvId == "GHSA-0001-ffff-ffff", Ct)).ModifiedNanos);
        }
        var feed = await h.FeedAsync("npm");
        Assert.Equal((1, Nanos(At(30)) - 1), (feed.PendingCount, feed.AppliedThroughNanos!.Value));
    }

    // Two modifications within one microsecond are both applied in order; a full listing whose rows render the same instants
    // with nine fractional digits fetches nothing.
    [Fact]
    public async Task Nanosecond_keys_order_modifications_and_rendering_does_not_refetch()
    {
        await using var h = await CreateAsync();
        h.Export.Put("npm", OsvFixtures.Record("GHSA-0001-gggg-gggg", "2026-10-10T12:34:45.408161350Z"));
        h.Export.Put("npm", OsvFixtures.Record("GHSA-0002-gggg-gggg", "2026-10-10T12:34:45.4Z"), listed: "2026-10-10T12:34:45.400000000Z");
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync("npm")).Kind);
        var changed = OsvFixtures.Record("GHSA-0001-gggg-gggg", "2026-10-10T12:34:45.408161359Z");
        changed["summary"] = "second";
        h.Export.Put("npm", changed);
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync("npm")).Kind);
        await using (var db = h.Db())
        {
            var stored = await db.AdvisoryRecords.SingleAsync(x => x.OsvId == "GHSA-0001-gggg-gggg", Ct);
            Assert.Equal((Nanos("2026-10-10T12:34:45.408161359Z"), "second"), (stored.ModifiedNanos, stored.Summary!));
        }

        h.Export.Conditional = false;
        h.Export.Requests.Clear();
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync("npm")).Kind);
        Assert.Equal(["npm/modified_id.csv"], h.Export.Requests.Select(x => x.Path));
        Assert.Equal(0, (await h.FeedAsync("npm")).PendingCount);
    }

    // Entries of an older parser version are reprocessed through the archive: an equal-key record is normalized again,
    // an older object never replaces a newer record, and Excluded and Rejected entries are evaluated again.
    [Fact]
    public async Task A_parser_version_change_reprocesses_every_entry()
    {
        await using var h = await CreateAsync();
        h.Export.Put("npm", OsvFixtures.Record("GHSA-0001-hhhh-hhhh", At(1)));
        h.Export.Put("npm", OsvFixtures.Record("GHSA-0002-hhhh-hhhh", At(5)));
        h.Export.Put("npm", OsvFixtures.Record("UBUNTU-CVE-2026-1", At(1)));
        var invalid = OsvFixtures.Record("GHSA-0003-hhhh-hhhh", At(1)); invalid["schema_version"] = "2.0.0";
        h.Export.Put("npm", invalid);
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync("npm")).Kind);
        var feed = await h.FeedAsync("npm");
        Assert.Equal((2, 1, 1), (feed.AppliedCount, feed.ExcludedCount, feed.RejectedCount));

        await using (var db = h.Db())
        {
            await db.Database.ExecuteSqlAsync($"""UPDATE intelligence.advisory_records SET "Summary" = 'stale', "ParserVersion" = 0""", Ct);
            await db.Database.ExecuteSqlAsync($"""UPDATE intelligence.advisory_feed_entries SET "ParserVersion" = 0""", Ct);
        }
        h.Export.Put("npm", OsvFixtures.Record("GHSA-0002-hhhh-hhhh", At(3)));
        h.Export.Requests.Clear();
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync("npm")).Kind);
        Assert.Contains(h.Export.Requests, x => x.Path == "npm/all.zip");
        Assert.DoesNotContain(h.Export.Requests, x => x.Conditional);
        await using var check = h.Db();
        var first = await check.AdvisoryRecords.SingleAsync(x => x.OsvId == "GHSA-0001-hhhh-hhhh", Ct);
        Assert.Equal(("Summary of GHSA-0001-hhhh-hhhh", AdvisoryCatalogue.ParserVersion), (first.Summary!, first.ParserVersion));
        var second = await check.AdvisoryRecords.SingleAsync(x => x.OsvId == "GHSA-0002-hhhh-hhhh", Ct);
        Assert.Equal(("stale", 0, Nanos(At(5))), (second.Summary!, second.ParserVersion, second.ModifiedNanos));
        var entries = await check.AdvisoryFeedEntries.ToDictionaryAsync(x => x.OsvId, Ct);
        Assert.Equal(AdvisoryCatalogue.ParserVersion, entries["UBUNTU-CVE-2026-1"].ParserVersion);
        Assert.Equal(AdvisoryCatalogue.ParserVersion, entries["GHSA-0003-hhhh-hhhh"].ParserVersion);
        // The newer record keeps its old parser version, so its row stays pending until an equal-key object arrives.
        Assert.Equal(0, entries["GHSA-0002-hhhh-hhhh"].ParserVersion);
        Assert.Equal(1, (await h.FeedAsync("npm")).PendingCount);
    }

    // GSD records are stored with their source; DRUPAL and other unlicensed sources are counted and not stored.
    [Fact]
    public async Task Licensed_sources_are_stored_and_others_are_excluded()
    {
        await using var h = await CreateAsync();
        h.Export.Put("Packagist", OsvFixtures.Record("DRUPAL-CONTRIB-2017-082", At(1), ecosystem: "Packagist:https://packages.drupal.org/8"));
        h.Export.Put("npm", "GSD-2022-1000008", OsvFixtures.Recorded("GSD-2022-1000008"), "2022-01-09T11:37:01.199689Z");
        h.Export.Put("npm", OsvFixtures.Record("UBUNTU-CVE-2026-2", At(1)));
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync("Packagist")).Kind);
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync("npm")).Kind);
        await using var db = h.Db();
        Assert.Equal([("GSD-2022-1000008", AdvisorySource.Gsd)], (await db.AdvisoryRecords.OrderBy(x => x.OsvId).ToArrayAsync(Ct)).Select(x => (x.OsvId, x.Source)));
        Assert.Equal([("DRUPAL-CONTRIB-2017-082", AdvisoryFeedOutcome.Excluded, OsvRecords.UnlicensedSource, Nanos(At(1))),
                ("UBUNTU-CVE-2026-2", AdvisoryFeedOutcome.Excluded, OsvRecords.UnlicensedSource, Nanos(At(1)))],
            (await db.AdvisoryFeedEntries.Where(x => x.Outcome != AdvisoryFeedOutcome.Applied).OrderBy(x => x.OsvId).ToArrayAsync(Ct))
                .Select(x => (x.OsvId, x.Outcome, x.Code!, x.ModifiedNanos)));
        Assert.Equal((0, 1, 0), ((await h.FeedAsync("Packagist")).AppliedCount, (await h.FeedAsync("Packagist")).ExcludedCount, (await h.FeedAsync("Packagist")).PendingCount));
        Assert.Equal((1, 1, 0), ((await h.FeedAsync("npm")).AppliedCount, (await h.FeedAsync("npm")).ExcludedCount, (await h.FeedAsync("npm")).PendingCount));
        Assert.Empty(await db.AdvisoryGroupMembers.Where(x => x.Token == "DRUPAL-CONTRIB-2017-082").ToArrayAsync(Ct));
    }

    // A record listed by two feeds arrives through both runs at once: it is stored once, both feeds hold an entry and one group exists.
    [Fact]
    public async Task One_record_from_two_feeds_at_once_is_stored_once()
    {
        await using var h = await CreateAsync();
        var record = OsvFixtures.Record("GHSA-0001-iiii-iiii", At(1), ["CVE-2026-0100"]);
        h.Export.Put("npm", record); h.Export.Put("PyPI", record);
        var newer = OsvFixtures.Record("GHSA-0002-iiii-iiii", At(2)); var older = OsvFixtures.Record("GHSA-0002-iiii-iiii", At(1));
        h.Export.Put("npm", newer); h.Export.Put("PyPI", older);
        var results = await Task.WhenAll(h.RunAsync("npm"), h.RunAsync("PyPI"));
        Assert.All(results, x => Assert.Equal(JobResultKind.Completed, x.Kind));
        await using var db = h.Db();
        Assert.Equal(2, await db.AdvisoryRecords.CountAsync(Ct));
        Assert.Equal(Nanos(At(2)), (await db.AdvisoryRecords.SingleAsync(x => x.OsvId == "GHSA-0002-iiii-iiii", Ct)).ModifiedNanos);
        Assert.Equal(4, await db.AdvisoryFeedEntries.CountAsync(x => x.Outcome == AdvisoryFeedOutcome.Applied, Ct));
        Assert.Equal(2, await db.AdvisoryGroups.CountAsync(Ct));
        await h.AssertInvariantsAsync();
    }

    // The operator opt-out requests no feed and reports every feed disabled; a feed subset requests only those feeds; the
    // export base URL must be HTTPS and feed names supported.
    [Fact]
    public async Task The_operator_opt_out_requests_no_feed_and_reports_every_feed_disabled()
    {
        await using var h = await CreateAsync();
        await h.Jobs.ClearAsync(AdvisorySync.FeedDefinition, Ct);
        var off = h.Options with { Enabled = false };
        await h.DispatchAsync(off);
        Assert.Empty(await FeedJobsAsync(h));
        await using (var db = h.Db())
            Assert.All(await AdvisorySync.StatusAsync(db, off, Ct), x => Assert.Equal(AdvisoryFeedState.Disabled, x.State));
        await using (var db = h.Db()) Assert.False(await db.AdvisoryFeeds.AnyAsync(x => x.Enabled, Ct));
        h.Export.Put("npm", OsvFixtures.Record("GHSA-0001-jjjj-jjjj", At(1)));
        await using (var db = h.Db())
        await using (var job = await h.JobAsync())
            Assert.Equal(JobResultKind.Completed, (await new OsvFeedExecutor(db, h.Client(off), off, h.Limits, h.Jobs.Operations,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<OsvFeedExecutor>.Instance).RunAsync(new() { Feed = "npm" }, job.Run, Ct)).Result!.Kind);
        Assert.Empty(h.Export.Requests);

        var npm = h.Options with { Feeds = ["npm"] };
        await h.DispatchAsync(npm);
        Assert.Equal(["feed:npm"], await FeedJobsAsync(h));
        IReadOnlyList<AdvisoryFeedStatus> status;
        await using (var db = h.Db()) status = await AdvisorySync.StatusAsync(db, npm, Ct);
        Assert.Equal(AdvisoryFeedState.Importing, status.Single(x => x.Feed == "npm").State);
        Assert.Equal(11, status.Count(x => x.State == AdvisoryFeedState.Disabled));
        await h.DispatchAsync();
        Assert.Equal(12, (await FeedJobsAsync(h)).Length);

        foreach (var url in new[] { "http://storage.googleapis.com/osv-vulnerabilities", "ftp://mirror.test/osv", "https://user:pw@mirror.test/osv", "relative" })
            Assert.Throws<InvalidOperationException>(() => new OsvSyncOptions { BaseUrl = url }.Validate());
        Assert.Throws<InvalidOperationException>(() => new OsvSyncOptions { Feeds = ["GIT"] }.Validate());
        new OsvSyncOptions { Feeds = ["GitHub Actions", "crates.io"] }.Validate();
    }

    private static async Task<string[]> FeedJobsAsync(AdvisoryHarness h) =>
        [.. (await h.Jobs.OutstandingAsync(AdvisorySync.FeedDefinition, Ct)).Where(x => !x.Running).Select(x => x.MergeKey!).Order(StringComparer.Ordinal)];

    private static async Task<IReadOnlyList<AdvisoryFeedStatus>> StatusAsync(AdvisoryHarness h)
    {
        await using var db = h.Db();
        return await AdvisorySync.StatusAsync(db, h.Options, Ct);
    }
}
