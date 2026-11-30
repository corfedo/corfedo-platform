using System.IO.Compression;
using System.Net;
using System.Text;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Weaknesses;
using Corfedo.Data.Execution;
using Corfedo.Intelligence.Weaknesses;
using Corfedo.Testing.Execution;
using Corfedo.Testing.Postgres;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Corfedo.Intelligence.Tests.Weaknesses;

[Trait("Category", "Integration")]
public sealed class WeaknessSyncTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The first run imports every entry kind; an unchanged archive is answered conditionally and only completes the run; a
    // new release replaces the entries and the checkpoint.
    [Fact]
    public async Task A_release_replaces_the_entries_and_later_runs_download_only_a_changed_archive()
    {
        await using var h = await Harness.CreateAsync();
        h.Server.Publish(Catalogue("4.19", Weakness("79", "Cross-site Scripting", "Draft"), Grouping("16", "Configuration"), View("1000", "Research Concepts")),
            "Thu, 30 Apr 2026 09:15:04 GMT");
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync()).Kind);
        var entries = await h.EntriesAsync();
        Assert.Equal([("CWE-1000", WeaknessKind.View, "Research Concepts"), ("CWE-16", WeaknessKind.Grouping, "Configuration"),
            ("CWE-79", WeaknessKind.Weakness, "Cross-site Scripting")], entries.Select(x => (x.CweId, x.Kind, x.Name)));
        Assert.Equal(("Summary of 79.", WeaknessStatus.Draft), (entries[2].Summary, entries[2].Status));
        var first = await h.CatalogueAsync();
        Assert.Equal(("4.19", new DateOnly(2026, 4, 30), 3, "Thu, 30 Apr 2026 09:15:04 GMT", (string?)null),
            (first.Version, first.ReleaseDate, first.EntryCount, first.LastModified, first.LastError));

        Assert.Equal(JobResultKind.Completed, (await h.RunAsync()).Kind);
        Assert.Equal([null, "Thu, 30 Apr 2026 09:15:04 GMT"], h.Server.Conditions);
        var unchanged = await h.CatalogueAsync();
        Assert.True(unchanged.LastCompletedAt > first.LastCompletedAt);
        Assert.Equal(3, (await h.EntriesAsync()).Length);

        h.Server.Publish(Catalogue("4.20", Weakness("79", "Improper Neutralization of Input", "Stable"), Weakness("89", "SQL Injection", "Stable")),
            "Fri, 01 May 2026 09:00:00 GMT");
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync()).Kind);
        Assert.Equal([("CWE-79", "Improper Neutralization of Input"), ("CWE-89", "SQL Injection")], (await h.EntriesAsync()).Select(x => (x.CweId, x.Name)));
        Assert.Equal(("4.20", 2, "Fri, 01 May 2026 09:00:00 GMT"), ((await h.CatalogueAsync()).Version, (await h.CatalogueAsync()).EntryCount,
            (await h.CatalogueAsync()).LastModified));
    }

    // An unavailable server, a malformed archive and a release with less than half the stored entries each record their
    // error and keep the stored list; the next good run downloads unconditionally and clears the error.
    [Fact]
    public async Task Failed_runs_keep_the_stored_list_and_record_their_error()
    {
        await using var h = await Harness.CreateAsync();
        h.Server.Publish(Catalogue("4.19", Weakness("79", "XSS", "Draft"), Weakness("89", "SQLi", "Draft"), Weakness("94", "Code Injection", "Draft")),
            "Thu, 30 Apr 2026 09:15:04 GMT");
        await h.RunAsync();

        h.Server.Status = HttpStatusCode.ServiceUnavailable;
        Assert.Equal((JobResultKind.Retry, CweCatalogueException.Unavailable), await OutcomeAsync(h));
        h.Server.Status = HttpStatusCode.OK;
        h.Server.Publish(Encoding.UTF8.GetBytes("not a zip"), "Fri, 01 May 2026 09:00:00 GMT");
        Assert.Equal((JobResultKind.Fail, WeaknessSync.InvalidCatalogue), await OutcomeAsync(h));
        h.Server.Publish(Catalogue("4.20", Weakness("79", "XSS", "Draft")), "Fri, 01 May 2026 09:00:00 GMT");
        Assert.Equal((JobResultKind.Fail, WeaknessSync.CatalogueShrunk), await OutcomeAsync(h));
        Assert.Equal(["CWE-79", "CWE-89", "CWE-94"], (await h.EntriesAsync()).Select(x => x.CweId));
        Assert.Equal(("4.19", WeaknessSync.CatalogueShrunk), ((await h.CatalogueAsync()).Version, (await h.CatalogueAsync()).LastError));

        h.Server.Publish(Catalogue("4.20", Weakness("79", "XSS", "Draft"), Weakness("89", "SQLi", "Draft")), "Fri, 01 May 2026 10:00:00 GMT");
        Assert.Equal(JobResultKind.Completed, (await h.RunAsync()).Kind);
        Assert.Null(h.Server.Conditions[^1]);
        Assert.Equal(("4.20", (string?)null), ((await h.CatalogueAsync()).Version, (await h.CatalogueAsync()).LastError));

        static async Task<(JobResultKind, string?)> OutcomeAsync(Harness h) => (await h.RunAsync()) is var r ? (r.Kind, r.Code) : default;
    }

    internal static string Weakness(string id, string name, string status, string? description = null) =>
        $"""<Weakness ID="{id}" Name="{name}" Abstraction="Base" Structure="Simple" Status="{status}"><Description>{description ?? $"Summary of {id}."}</Description><Related_Weaknesses/></Weakness>""";

    internal static string Grouping(string id, string name) => $"""<Grouping ID="{id}" Name="{name}" Status="Draft"><Summary>Summary of {id}.</Summary></Grouping>""";

    internal static string Category(string id, string name) => $"""<Category ID="{id}" Name="{name}" Status="Draft"><Summary>Summary of {id}.</Summary></Category>""";

    internal static string View(string id, string name) => $"""<View ID="{id}" Name="{name}" Type="Graph" Status="Stable"><Objective>Summary of {id}.</Objective></View>""";

    internal static byte[] Catalogue(string version, params string[] entries) => CatalogueIn("http://cwe.mitre.org/cwe-8", version, entries);

    internal static byte[] CatalogueIn(string ns, string version, params string[] entries)
    {
        string Section(string name, string element) => $"<{name}>{string.Concat(entries.Where(x => x.StartsWith("<" + element + " ", StringComparison.Ordinal)))}</{name}>";
        return Zip($"""
            <?xml version="1.0" encoding="UTF-8"?><Weakness_Catalog Name="CWE" Version="{version}" Date="2026-04-30" xmlns="{ns}">
            {Section("Weaknesses", "Weakness")}{Section("Categories", "Category")}{Section("Groupings", "Grouping")}{Section("Views", "View")}<External_References/></Weakness_Catalog>
            """);
    }

    internal static byte[] Zip(string xml)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        using (var writer = new StreamWriter(zip.CreateEntry("cwec_v4.xml").Open())) writer.Write(xml.TrimStart());
        return buffer.ToArray();
    }

    /// <summary>Serves one archive with its Last-Modified value and answers a matching If-Modified-Since with 304.</summary>
    private sealed class FakeServer : HttpMessageHandler
    {
        private byte[] _archive = [];
        private string _lastModified = "";
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public List<string?> Conditions { get; } = [];

        public void Publish(byte[] archive, string lastModified) => (_archive, _lastModified) = (archive, lastModified);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var condition = request.Headers.TryGetValues("If-Modified-Since", out var values) ? values.Single() : null;
            Conditions.Add(condition);
            if (Status != HttpStatusCode.OK) return Task.FromResult(new HttpResponseMessage(Status));
            if (condition == _lastModified) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_archive) };
            response.Content.Headers.LastModified = DateTimeOffset.Parse(_lastModified, System.Globalization.CultureInfo.InvariantCulture);
            return Task.FromResult(response);
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        public required PostgresDatabase Database { get; init; }
        public required TestJobs Jobs { get; init; }
        public FakeServer Server { get; } = new();

        public static async Task<Harness> CreateAsync()
        {
            var database = await PostgresDatabase.CreateAsync();
            return new() { Database = database, Jobs = await TestJobs.StartAsync(database.ConnectionString) };
        }

        private CorfedoDbContext Db() => new(ProductDatabaseOptions.Create(Database.ConnectionString), new() { Kind = DatabaseAccessKind.System });

        public async Task<JobResult> RunAsync()
        {
            var options = new CweSyncOptions { Url = "https://cwe.test/cwec_latest.xml.zip" };
            await using var db = Db();
            await using var job = await Jobs.HoldAsync(cancellationToken: Ct);
            return (await new CweSyncExecutor(db, new CweCatalogueClient(new HttpClient(Server, false), options), options, NullLogger<CweSyncExecutor>.Instance)
                .RunAsync(new(), job.Run, Ct)).Result!;
        }

        public async Task<WeaknessEntry[]> EntriesAsync()
        {
            await using var db = Db();
            return await db.WeaknessEntries.OrderBy(x => x.CweId).ToArrayAsync(Ct);
        }

        public async Task<WeaknessCatalogue> CatalogueAsync()
        {
            await using var db = Db();
            return await db.WeaknessCatalogues.SingleAsync(Ct);
        }

        public async ValueTask DisposeAsync()
        {
            await Jobs.DisposeAsync();
            await Database.DisposeAsync();
        }
    }
}

[Trait("Category", "Unit")]
public sealed class CweReaderTests
{
    // Kinds, statuses and whitespace are read as published, and a schema 8 Category is a grouping; a list in another
    // schema namespace, a DTD, a duplicate ID, an unknown status or a missing version rejects the whole list.
    [Fact]
    public void The_reader_accepts_only_a_well_formed_CWE_list()
    {
        var release = CweReader.Read(WeaknessSyncTests.Catalogue("4.20", WeaknessSyncTests.Weakness("79", "XSS", "Deprecated", "  Line one\n\t  line two  "),
            WeaknessSyncTests.Grouping("16", "Configuration"), WeaknessSyncTests.Category("19", "Data Processing Errors")));
        Assert.Equal(("4.20", new DateOnly(2026, 4, 30)), (release.Version, release.ReleaseDate));
        Assert.Equal([("CWE-16", WeaknessKind.Grouping, WeaknessStatus.Draft, "Summary of 16."), ("CWE-19", WeaknessKind.Grouping, WeaknessStatus.Draft, "Summary of 19."), ("CWE-79", WeaknessKind.Weakness, WeaknessStatus.Deprecated, "Line one line two")],
            release.Entries.Select(x => (x.CweId, x.Kind, x.Status, x.Summary)));
        var longSummary = CweReader.Read(WeaknessSyncTests.Catalogue("4.20", WeaknessSyncTests.Weakness("1", "Long", "Draft", new string('x', 5000)))).Entries[0].Summary!;
        Assert.Equal((4000, '…'), (longSummary.Length, longSummary[^1]));

        Assert.Throws<InvalidDataException>(() => CweReader.Read(WeaknessSyncTests.CatalogueIn("http://cwe.mitre.org/cwe-7", "4.19", WeaknessSyncTests.Weakness("79", "XSS", "Draft"))));
        Assert.Throws<InvalidDataException>(() => CweReader.Read(WeaknessSyncTests.Zip("""<?xml version="1.0"?><!DOCTYPE x [<!ENTITY a "b">]><Weakness_Catalog xmlns="http://cwe.mitre.org/cwe-8" Version="1" Date="2026-04-30"/>""")));
        Assert.Throws<InvalidDataException>(() => CweReader.Read(WeaknessSyncTests.Catalogue("4.20", WeaknessSyncTests.Weakness("79", "XSS", "Draft"), WeaknessSyncTests.Weakness("79", "Again", "Draft"))));
        Assert.Throws<InvalidDataException>(() => CweReader.Read(WeaknessSyncTests.Catalogue("4.20", WeaknessSyncTests.Weakness("79", "XSS", "Retired"))));
        Assert.Throws<InvalidDataException>(() => CweReader.Read(WeaknessSyncTests.Zip("""<Weakness_Catalog xmlns="http://cwe.mitre.org/cwe-8" Date="2026-04-30"><Weaknesses/></Weakness_Catalog>""")));
        Assert.Throws<InvalidDataException>(() => CweReader.Read(WeaknessSyncTests.Catalogue("4.20")));
    }
}
