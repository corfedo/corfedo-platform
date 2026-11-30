using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Corfedo.Data.Configuration.Weaknesses;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Weaknesses;
using Corfedo.Features.Fleet;
using Corfedo.Runtime.Scheduling;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Corfedo.Intelligence.Weaknesses;

public sealed record SyncWeaknessCatalogue;

/// <summary>
/// Import of MITRE's CWE list, which names and summarizes the CWE IDs that advisories carry. A periodic run downloads the
/// zipped XML list when it changed and replaces the stored entries in one transaction. No request carries tenant data.
/// </summary>
public static class WeaknessSync
{
    public const string Source = "mitre-cwe";
    public const string InvalidCatalogue = "invalid_catalogue";
    public const string CatalogueShrunk = "catalogue_shrunk";

    public static readonly JobDefinition<SyncWeaknessCatalogue> Definition = JobDefinition.Create<SyncWeaknessCatalogue>("weaknesses.cwe-sync", policy: new()
    {
        Attempts = 5, Backoff = Backoff.Exponential(TimeSpan.FromMinutes(5), TimeSpan.FromHours(2))
    });
}

/// <summary>One release of the CWE list as read from MITRE's XML.</summary>
public sealed record CweRelease
{
    public required string Version { get; init; }
    public required DateOnly ReleaseDate { get; init; }
    public required IReadOnlyList<WeaknessEntry> Entries { get; init; }
}

/// <summary>
/// Reads the archive's single XML file: the catalogue's version and date and every weakness, grouping and view with its ID,
/// name, status and summary text. Throws InvalidDataException for anything that is not a well-formed CWE list.
/// Only CWE schema 8 is read: MITRE changes the namespace with each major schema version, and a major version may rename
/// the sections read here, so a list in another namespace is rejected rather than read incompletely.
/// </summary>
public static class CweReader
{
    public const long MaximumXmlBytes = 512L * 1024 * 1024;
    private static readonly XNamespace Cwe = "http://cwe.mitre.org/cwe-8";

    public static CweRelease Read(byte[] archive)
    {
        try
        {
            using var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
            var files = zip.Entries.Where(x => x.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (files.Length != 1 || files[0].Length > MaximumXmlBytes) throw new InvalidDataException("The archive must hold one CWE list.");
            using var stream = files[0].Open();
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, MaxCharactersInDocument = MaximumXmlBytes
            });
            reader.MoveToContent();
            if (reader.LocalName != "Weakness_Catalog" || reader.NamespaceURI != Cwe.NamespaceName)
                throw new InvalidDataException("The file is not a CWE list.");
            var version = reader.GetAttribute("Version");
            var date = reader.GetAttribute("Date");
            if (version is not { Length: > 0 and <= 32 } || !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var released))
                throw new InvalidDataException("The CWE list has no version or date.");
            var entries = new Dictionary<string, WeaknessEntry>(StringComparer.Ordinal);
            reader.Read();
            while (!reader.EOF)
            {
                if (reader.NodeType == XmlNodeType.Element && reader.NamespaceURI == Cwe.NamespaceName
                    && Kind(reader.LocalName) is { } kind && reader.Depth == 2)
                {
                    var element = (XElement)XNode.ReadFrom(reader);
                    var entry = Entry(element, kind);
                    if (!entries.TryAdd(entry.CweId, entry)) throw new InvalidDataException($"{entry.CweId} appears twice.");
                }
                else reader.Read();
            }
            if (entries.Count == 0) throw new InvalidDataException("The CWE list has no entries.");
            return new() { Version = version, ReleaseDate = released, Entries = [.. entries.Values.OrderBy(x => x.CweId, StringComparer.Ordinal)] };
        }
        catch (XmlException error)
        {
            throw new InvalidDataException("The CWE list is not well-formed XML.", error);
        }
    }

    // Schema 8 names categories groupings and still allows the Category element; both are the same kind.
    private static WeaknessKind? Kind(string element) => element switch
    {
        "Weakness" => WeaknessKind.Weakness, "Grouping" or "Category" => WeaknessKind.Grouping, "View" => WeaknessKind.View, _ => null
    };

    private static WeaknessEntry Entry(XElement element, WeaknessKind kind)
    {
        var id = (string?)element.Attribute("ID");
        var name = (string?)element.Attribute("Name");
        if (id is not { Length: > 0 and <= 10 } || id.AsSpan().IndexOfAnyExceptInRange('0', '9') >= 0 || name is not { Length: > 0 and <= 512 })
            throw new InvalidDataException("A CWE entry has no valid ID or name.");
        var status = (string?)element.Attribute("Status") switch
        {
            "Stable" => WeaknessStatus.Stable, "Usable" => WeaknessStatus.Usable, "Draft" => WeaknessStatus.Draft,
            "Incomplete" => WeaknessStatus.Incomplete, "Obsolete" => WeaknessStatus.Obsolete, "Deprecated" => WeaknessStatus.Deprecated,
            var other => throw new InvalidDataException($"CWE-{id} has an unknown status: {other}.")
        };
        var text = element.Element(Cwe + (kind switch { WeaknessKind.Weakness => "Description", WeaknessKind.Grouping => "Summary", _ => "Objective" }))?.Value;
        return new() { CweId = "CWE-" + id, Kind = kind, Name = name, Status = status, Summary = Collapse(text) };
    }

    // Whitespace runs become one space; the text is cut at the stored bound on a character boundary.
    private static string? Collapse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var builder = new StringBuilder(Math.Min(text.Length, WeaknessLimits.Summary));
        foreach (var c in text.AsSpan().Trim())
        {
            if (char.IsWhiteSpace(c)) { if (builder[^1] != ' ') builder.Append(' '); }
            else builder.Append(c);
        }
        if (builder.Length <= WeaknessLimits.Summary) return builder.ToString();
        var cut = WeaknessLimits.Summary - 1;
        if (char.IsHighSurrogate(builder[cut - 1])) cut--;
        return builder.ToString(0, cut) + "…";
    }
}

/// <summary>
/// The periodic import. A stored list makes the download conditional on its Last-Modified value; a changed archive is read
/// in full and replaces every entry and the checkpoint in one transaction. A release with less than half the stored
/// entries is treated as damaged and not applied. Failures keep the stored list and record their code on the checkpoint.
/// </summary>
public sealed class CweSyncExecutor(CorfedoDbContext db, CweCatalogueClient client, CweSyncOptions options, ILogger<CweSyncExecutor> logger)
    : IJobHandler<SyncWeaknessCatalogue>
{
    public async ValueTask<JobDisposition> RunAsync(SyncWeaknessCatalogue args, JobRun run, CancellationToken cancellationToken)
    {
        if (!options.Enabled) return JobResult.Completed;
        var started = Stopwatch.GetTimestamp();
        var stored = await db.WeaknessCatalogues.AsNoTracking().SingleOrDefaultAsync(x => x.Source == WeaknessSync.Source, cancellationToken);
        CweDownload download;
        try
        {
            download = await client.GetAsync(stored is { EntryCount: > 0, LastError: null } ? stored.LastModified : null, cancellationToken);
        }
        catch (CweCatalogueException error)
        {
            await CheckpointAsync(run, null, null, error.Code, cancellationToken);
            return error.Retryable ? JobResult.Retry(TimeSpan.Zero, error.Code) : JobResult.Fail(error.Code);
        }
        if (download.NotModified)
        {
            await CheckpointAsync(run, null, null, null, cancellationToken);
            return JobResult.Completed;
        }
        CweRelease release;
        try
        {
            release = CweReader.Read(download.Archive);
        }
        catch (InvalidDataException)
        {
            await CheckpointAsync(run, null, null, WeaknessSync.InvalidCatalogue, cancellationToken);
            return JobResult.Fail(WeaknessSync.InvalidCatalogue);
        }
        if (stored is { EntryCount: > 0 } && release.Entries.Count * 2L < stored.EntryCount)
        {
            await CheckpointAsync(run, null, null, WeaknessSync.CatalogueShrunk, cancellationToken);
            return JobResult.Fail(WeaknessSync.CatalogueShrunk);
        }
        await CheckpointAsync(run, release, download.LastModified, null, cancellationToken);
        logger.CatalogueImported(release.Version, release.Entries.Count, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return JobResult.Completed;
    }

    // Records a run. With a release, its entries replace the stored ones and the checkpoint takes its version; otherwise
    // only the run time and error change, and a run without an error also counts as completed.
    private async Task CheckpointAsync(JobRun run, CweRelease? release, string? lastModified, string? error,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO weaknesses.catalogues ("Source", "EntryCount") VALUES ({WeaknessSync.Source}, 0) ON CONFLICT ("Source") DO NOTHING
            """, cancellationToken);
        var catalogue = await db.WeaknessCatalogues.FromSql($"""SELECT * FROM weaknesses.catalogues WHERE "Source" = {WeaknessSync.Source} FOR UPDATE""")
            .SingleAsync(cancellationToken);
        await run.GuardAsync(db, cancellationToken);
        if (release is not null)
        {
            await db.WeaknessEntries.ExecuteDeleteAsync(cancellationToken);
            db.WeaknessEntries.AddRange(release.Entries);
            catalogue.Version = release.Version;
            catalogue.ReleaseDate = release.ReleaseDate;
            catalogue.LastModified = lastModified;
            catalogue.EntryCount = release.Entries.Count;
        }
        var now = await FleetDatabaseClock.ReadAsync(db, cancellationToken);
        catalogue.LastRunAt = now;
        if (error is null) catalogue.LastCompletedAt = now;
        catalogue.LastError = error;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (error is not null) logger.CatalogueRunFailed(error);
    }
}

internal static partial class WeaknessSyncLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "CWE list {Version}: {Entries} entries imported in {Elapsed} ms.")]
    internal static partial void CatalogueImported(this ILogger logger, string version, int entries, long elapsed);
    [LoggerMessage(Level = LogLevel.Warning, Message = "CWE list import ended with {Error}.")]
    internal static partial void CatalogueRunFailed(this ILogger logger, string error);
}
