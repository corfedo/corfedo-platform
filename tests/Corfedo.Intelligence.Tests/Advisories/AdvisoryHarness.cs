using System.Text.Json.Nodes;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Data.Execution;
using Corfedo.Intelligence.Advisories;
using Corfedo.Intelligence.Vulnerabilities;
using Corfedo.Testing.Execution;
using Corfedo.Testing.Postgres;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Corfedo.Intelligence.Tests.Advisories;

/// <summary>
/// A migrated database with feed rows, the fake export and helpers to run feeds and apply batches under job attempts of <see cref="Jobs"/>, which
/// also holds the feed and fan-out jobs that the code requests.
/// </summary>
internal sealed class AdvisoryHarness : IAsyncDisposable
{
    public required PostgresDatabase Database { get; init; }
    public TestJobs Jobs { get; private set; } = null!;
    public FakeOsvExport Export { get; } = new();
    public OsvSyncOptions Options { get; private set; } = null!;
    public AdvisorySyncLimits Limits { get; set; } = new();
    private string _temp = "";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<AdvisoryHarness> CreateAsync()
    {
        var harness = new AdvisoryHarness { Database = await PostgresDatabase.CreateAsync() };
        harness.Jobs = await TestJobs.StartAsync(harness.Database.ConnectionString, AdvisorySync.FeedDefinition, VulnerabilityAnalysis.FanOutDefinition);
        harness._temp = Path.Combine(Path.GetTempPath(), "corfedo-osv-test-" + Guid.NewGuid().ToString("N"));
        harness.Options = new() { BaseUrl = FakeOsvExport.BaseUrl, TemporaryDirectory = harness._temp, RequestTimeout = TimeSpan.FromSeconds(5) };
        await harness.DispatchAsync();
        return harness;
    }

    public CorfedoDbContext Db() => new(ProductDatabaseOptions.Create(Database.ConnectionString), new() { Kind = DatabaseAccessKind.System });

    public OsvExportClient Client(OsvSyncOptions? options = null) => new(new HttpClient(Export, false), options ?? Options);

    /// <summary>Runs the dispatcher with the given options; it records the feed rows and requests feed runs.</summary>
    public async Task DispatchAsync(OsvSyncOptions? options = null)
    {
        await using var db = Db();
        await using var job = await JobAsync();
        Assert.Equal(JobResultKind.Completed, (await new OsvSyncExecutor(db, options ?? Options, Jobs.Operations).RunAsync(new(), job.Run, Ct)).Result!.Kind);
    }

    public async Task<JobResult> RunAsync(string feed, CancellationToken? cancellationToken = null, CorfedoDbContext? context = null)
    {
        await using var owned = context is null ? Db() : null;
        var db = context ?? owned!;
        await using var job = await JobAsync();
        return (await new OsvFeedExecutor(db, Client(), Options, Limits, Jobs.Operations, NullLogger<OsvFeedExecutor>.Instance)
            .RunAsync(new() { Feed = feed }, job.Run, cancellationToken ?? Ct)).Result!;
    }

    /// <summary>Applies records in one batch for a feed, each requested by a listing row with its own key.</summary>
    public async Task<AdvisoryBatchResult> ApplyAsync(string feed, params JsonObject[] records)
    {
        await using var db = Db();
        await using var job = await JobAsync();
        return await AdvisoryApply.ApplyAsync(db, Jobs.Operations, job.Run, new()
        {
            Feed = feed,
            Fetched = [.. records.Select(x => new AdvisoryFetch
            {
                Outcome = OsvRecords.Evaluate(x["id"]!.GetValue<string>(), OsvFixtures.Bytes(x)),
                ListingNanos = Nanos(x["modified"]!.GetValue<string>())
            })]
        }, Ct);
    }

    /// <summary>A running installation job attempt, whose lease guards the apply transaction; disposing it ends the attempt.</summary>
    public Task<JobHold> JobAsync() => Jobs.HoldAsync(cancellationToken: Ct);

    public async Task<AdvisoryGroup> GroupOfAsync(string token)
    {
        await using var db = Db();
        var groupId = await db.AdvisoryGroupMembers.Where(x => x.Token == token).Select(x => x.GroupId).SingleAsync(Ct);
        return await db.AdvisoryGroups.SingleAsync(x => x.GroupId == groupId, Ct);
    }

    public async Task<string[]> MembersAsync(long groupId)
    {
        await using var db = Db();
        return [.. (await db.AdvisoryGroupMembers.Where(x => x.GroupId == groupId).Select(x => x.Token).ToArrayAsync(Ct)).Order(StringComparer.Ordinal)];
    }

    public async Task<AdvisoryFeed> FeedAsync(string feed)
    {
        await using var db = Db();
        return await db.AdvisoryFeeds.SingleAsync(x => x.Feed == feed, Ct);
    }

    /// <summary>
    /// Group invariants: every stored record ID and claimed alias token belongs to exactly one active group and no other
    /// token is a member; every active group has members; merged groups have none.
    /// </summary>
    public async Task AssertInvariantsAsync()
    {
        await using var db = Db();
        var tokens = await db.Database.SqlQuery<string>($"""
            SELECT "OsvId" AS "Value" FROM intelligence.advisory_records
            UNION SELECT "Target" FROM intelligence.advisory_record_links WHERE "Kind" = {(short)AdvisoryLinkKind.Alias}
            """).ToArrayAsync(Ct);
        var members = await db.AdvisoryGroupMembers.Join(db.AdvisoryGroups, m => m.GroupId, g => g.GroupId, (m, g) => new { m.Token, g.State }).ToArrayAsync(Ct);
        Assert.Equal(tokens.Order(StringComparer.Ordinal), members.Select(x => x.Token).Order(StringComparer.Ordinal));
        Assert.All(members, x => Assert.Equal(AdvisoryGroupState.Active, x.State));
        Assert.False(await db.AdvisoryGroups.AnyAsync(g => g.State == AdvisoryGroupState.Active && !db.AdvisoryGroupMembers.Any(m => m.GroupId == g.GroupId), Ct));
        Assert.False(await db.AdvisoryGroups.AnyAsync(g => g.State == AdvisoryGroupState.Merged && g.MergedIntoGroupId == null, Ct));
    }

    public static long Nanos(string text) => OsvTimestamps.TryParse(text, out var nanos) ? nanos : throw new ArgumentException(text);

    // Second n of a fixed day, as an OSV timestamp.
    public static string At(int second, string fraction = "") => DateTimeOffset.Parse("2026-03-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture)
        .AddSeconds(second).ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + fraction + "Z";

    public async ValueTask DisposeAsync()
    {
        if (Directory.Exists(_temp)) Directory.Delete(_temp, true);
        if (Jobs is not null) await Jobs.DisposeAsync();
        await Database.DisposeAsync();
    }
}
