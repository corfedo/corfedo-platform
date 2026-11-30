using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Intelligence.Dependencies;

namespace Corfedo.Intelligence.Advisories;

/// <summary>A record normalized for storage: the record row and its child rows, numbered in published order.</summary>
public sealed record NormalizedAdvisory
{
    public required AdvisoryRecord Record { get; init; }
    public required IReadOnlyList<AdvisoryRecordLink> Links { get; init; }
    public required IReadOnlyList<AdvisoryAffected> Affected { get; init; }
    public required IReadOnlyList<AdvisoryRange> Ranges { get; init; }
    public required IReadOnlyList<AdvisoryRangeEvent> Events { get; init; }
    public required IReadOnlyList<AdvisorySeverityEntry> Severities { get; init; }
    public required IReadOnlyList<AdvisoryReference> References { get; init; }
    public required IReadOnlyList<AdvisoryCwe> Cwes { get; init; }
    // Size of the record's JSON, for batch bounds.
    public required int Bytes { get; init; }
    public IEnumerable<string> Aliases => Links.Where(x => x.Kind == AdvisoryLinkKind.Alias).Select(x => x.Target);
}

/// <summary>The evaluation of one record: stored (Advisory set), or Excluded or Rejected with a code.</summary>
public sealed record OsvRecordOutcome
{
    public required string OsvId { get; init; }
    public required AdvisoryFeedOutcome Outcome { get; init; }
    public string? Code { get; init; }
    public NormalizedAdvisory? Advisory { get; init; }
}

/// <summary>
/// Decodes and normalizes OSV records. Unknown fields are ignored because schema minor versions only add fields; a schema
/// major version other than 1 is rejected. Values over a bound reject the record and are never truncated. Text that
/// PostgreSQL cannot store (NUL, unpaired surrogates) also rejects it.
/// </summary>
public static partial class OsvRecords
{
    public const int MaximumRecordBytes = 4 * 1024 * 1024;
    public const int MaximumIdLength = 128;
    public const int MaximumSummaryLength = 1024;
    public const int MaximumDetailsLength = 256 * 1024;
    public const int MaximumReferences = 1024;
    public const int MaximumUrlLength = 2048;
    public const int MaximumNameLength = 1024;
    public const int MaximumValueLength = 1024;
    public const int MaximumEcosystemLength = 256;
    public const int MaximumSchemaVersionLength = 32;
    public const int MaximumTypeLength = 64;

    public const string InvalidRecord = "invalid_record";
    public const string IdMismatch = "id_mismatch";
    public const string RecordBound = "record_bound";
    public const string UnsupportedSchema = "unsupported_schema";
    public const string UnlicensedSource = "unlicensed_source";

    /// <summary>Evaluates the record published as <paramref name="expectedId"/>.</summary>
    public static OsvRecordOutcome Evaluate(string expectedId, ReadOnlySpan<byte> json)
    {
        if (json.Length > MaximumRecordBytes) return Rejected(expectedId, RecordBound);
        OsvRecordDocument? document;
        try
        {
            document = JsonSerializer.Deserialize(json, OsvJsonContext.Default.OsvRecordDocument);
        }
        catch (JsonException)
        {
            return Rejected(expectedId, InvalidRecord);
        }
        if (document?.Id is null) return Rejected(expectedId, InvalidRecord);
        if (!string.Equals(document.Id, expectedId, StringComparison.Ordinal)) return Rejected(expectedId, IdMismatch);
        if (document.SchemaVersion is { } schema && (schema.Length > MaximumSchemaVersionLength || schema.Split('.')[0] != "1"))
            return Rejected(expectedId, UnsupportedSchema);
        if (AdvisoryCatalogue.SourceOf(expectedId) is not { } source)
            return new() { OsvId = expectedId, Outcome = AdvisoryFeedOutcome.Excluded, Code = UnlicensedSource };
        try
        {
            return new() { OsvId = expectedId, Outcome = AdvisoryFeedOutcome.Applied, Advisory = Normalize(document, source, json.Length) };
        }
        catch (RecordRejectedException rejected)
        {
            return Rejected(expectedId, rejected.Code);
        }
    }

    private static OsvRecordOutcome Rejected(string id, string code) => new() { OsvId = id, Outcome = AdvisoryFeedOutcome.Rejected, Code = code };

    private static NormalizedAdvisory Normalize(OsvRecordDocument d, AdvisorySource source, int bytes)
    {
        var id = Id(d.Id);
        var modified = Timestamp(d.Modified ?? throw Invalid());
        var links = new List<AdvisoryRecordLink>();
        void AddLinks(List<string?>? targets, AdvisoryLinkKind kind)
        {
            // A repeated claim is one link; the key is (record, kind, target).
            foreach (var target in (targets ?? []).Select(Id).Distinct(StringComparer.Ordinal))
                links.Add(new() { OsvId = id, Kind = kind, Target = target });
        }
        AddLinks(d.Aliases, AdvisoryLinkKind.Alias);
        AddLinks(d.Related, AdvisoryLinkKind.Related);
        AddLinks(d.Upstream, AdvisoryLinkKind.Upstream);

        var affected = new List<AdvisoryAffected>();
        var ranges = new List<AdvisoryRange>();
        var events = new List<AdvisoryRangeEvent>();
        var severities = new List<AdvisorySeverityEntry>();
        foreach (var s in d.Severity ?? []) severities.Add(Severity(id, severities.Count, null, s));
        foreach (var a in d.Affected ?? [])
        {
            if (a is null) throw Invalid();
            var ordinal = affected.Count;
            var row = new AdvisoryAffected { OsvId = id, AffectedOrdinal = ordinal, Versions = [.. (a.Versions ?? []).Select(x => Text(x, MaximumValueLength))] };
            if (a.Package is { } package)
            {
                var ecosystem = Text(package.Ecosystem, MaximumEcosystemLength);
                var name = Text(package.Name, MaximumNameLength);
                var (mapped, suffix) = AdvisoryCatalogue.MapEcosystem(ecosystem);
                row.OsvEcosystem = ecosystem;
                row.EcosystemSuffix = suffix;
                row.Ecosystem = mapped;
                row.Name = name;
                row.CanonicalName = mapped is { } e ? PackageEcosystems.CanonicalName(e, name) : null;
                row.Purl = package.Purl is null ? null : Text(package.Purl, MaximumUrlLength);
            }
            affected.Add(row);
            var rangeOrdinal = 0;
            foreach (var r in a.Ranges ?? [])
            {
                if (r is null) throw Invalid();
                var type = r.Type switch
                {
                    "SEMVER" => AdvisoryRangeType.Semver, "ECOSYSTEM" => AdvisoryRangeType.Ecosystem, "GIT" => AdvisoryRangeType.Git, _ => throw Invalid()
                };
                // The repository identifies the commits of a Git range and is defined for no other type.
                if ((type == AdvisoryRangeType.Git) != (r.Repo is not null)) throw Invalid();
                var range = new AdvisoryRange
                {
                    OsvId = id, AffectedOrdinal = ordinal, RangeOrdinal = rangeOrdinal++, Type = type,
                    Repo = r.Repo is null ? null : Text(r.Repo, MaximumUrlLength)
                };
                ranges.Add(range);
                var eventOrdinal = 0;
                foreach (var e in r.Events ?? [])
                {
                    if (e is null) throw Invalid();
                    (AdvisoryEventKind Kind, string? Value)[] values =
                        [(AdvisoryEventKind.Introduced, e.Introduced), (AdvisoryEventKind.Fixed, e.Fixed),
                         (AdvisoryEventKind.LastAffected, e.LastAffected), (AdvisoryEventKind.Limit, e.Limit)];
                    var set = values.Where(x => x.Value is not null).ToArray();
                    if (set.Length != 1) throw Invalid();
                    events.Add(new()
                    {
                        OsvId = id, AffectedOrdinal = ordinal, RangeOrdinal = range.RangeOrdinal, EventOrdinal = eventOrdinal++, Kind = set[0].Kind,
                        Value = Text(set[0].Value, MaximumValueLength)
                    });
                }
            }
            foreach (var s in a.Severity ?? []) severities.Add(Severity(id, severities.Count, ordinal, s));
        }

        var references = new List<AdvisoryReference>();
        foreach (var r in d.References ?? [])
        {
            if (r is null) throw Invalid();
            if (references.Count == MaximumReferences) throw Bound();
            references.Add(new() { OsvId = id, ReferenceOrdinal = references.Count, Type = ReferenceType(r.Type), Url = Text(r.Url, MaximumUrlLength) });
        }

        var specific = d.DatabaseSpecific is { ValueKind: JsonValueKind.Object } value ? value : (JsonElement?)null;
        var cwes = new List<AdvisoryCwe>();
        if (specific?.TryGetProperty("cwe_ids", out var cweIds) == true && cweIds.ValueKind == JsonValueKind.Array)
            foreach (var cwe in cweIds.EnumerateArray())
                if (cwe.ValueKind == JsonValueKind.String && cwe.GetString() is { } text && IsCwe(text) && cwes.All(x => x.CweId != text))
                    cwes.Add(new() { OsvId = id, CweId = text });
        var label = specific?.TryGetProperty("severity", out var severity) == true && severity.ValueKind == JsonValueKind.String
            ? severity.GetString() switch
            {
                "LOW" => DatabaseSeverity.Low, "MODERATE" => DatabaseSeverity.Medium, "HIGH" => DatabaseSeverity.High,
                "CRITICAL" => DatabaseSeverity.Critical, _ => (DatabaseSeverity?)null
            }
            : null;
        var malware = id.StartsWith("MAL-", StringComparison.Ordinal) || specific?.TryGetProperty("malicious-packages-origins", out _) == true;

        var record = new AdvisoryRecord
        {
            OsvId = id, Source = source, SchemaVersion = d.SchemaVersion, ModifiedNanos = modified, Modified = OsvTimestamps.ToDateTimeOffset(modified),
            Published = d.Published is null ? null : OsvTimestamps.ToDateTimeOffset(Timestamp(d.Published)),
            Withdrawn = d.Withdrawn is null ? null : OsvTimestamps.ToDateTimeOffset(Timestamp(d.Withdrawn)),
            Summary = d.Summary is null ? null : Text(d.Summary, MaximumSummaryLength),
            Details = d.Details is null ? null : Details(Text(d.Details, MaximumDetailsLength)),
            Classification = malware ? AdvisoryClassification.Malware : AdvisoryClassification.Vulnerability,
            DatabaseSeverity = label, ParserVersion = AdvisoryCatalogue.ParserVersion
        };
        ApplySeverity(record, severities);
        return new()
        {
            Record = record, Links = links, Affected = affected, Ranges = ranges, Events = events, Severities = severities, References = references,
            Cwes = cwes, Bytes = bytes
        };
    }

    // Removes the upstream editing notice and its separator while retaining every source's description and provenance.
    [GeneratedRegex(@"^(?:[ \t]*---[ \t]*\r?\n)?[ \t]*(?:_-= Per source details\. Do not edit below this line\.=-_|-= Per source details\. Do not edit below this line\.=-)[ \t]*(?:\r?\n|$)", RegexOptions.Multiline)]
    private static partial Regex SourceDetailsNotice();

    private static string Details(string text)
    {
        text = SourceDetailsNotice().Replace(text, "");
        var start = 0;
        while (start < text.Length)
        {
            var newline = text.IndexOf('\n', start);
            var end = newline < 0 ? text.Length : newline;
            if (!text.AsSpan(start, end - start).IsWhiteSpace()) break;
            start = newline < 0 ? end : newline + 1;
        }
        // Leading blank lines are presentation noise; indentation on the first content line is Markdown syntax.
        return text[start..];
    }

    // Record severity: the CVSS rating of the highest-scoring v3 vector that parses; otherwise the publisher label; otherwise
    // NotCalculated when only v4, v2 or other vectors exist; otherwise Unknown.
    private static void ApplySeverity(AdvisoryRecord record, List<AdvisorySeverityEntry> severities)
    {
        var best = severities.Where(x => x.Type == AdvisorySeverityType.CvssV3)
            .Select(x => (x.Score, Tenths: CvssV3.BaseScoreTenths(x.Score))).Where(x => x.Tenths is not null)
            .OrderByDescending(x => x.Tenths).ThenBy(x => x.Score, StringComparer.Ordinal).FirstOrDefault();
        if (best.Tenths is { } tenths)
        {
            var rating = CvssV3.Rating(tenths);
            record.CvssV3Score = tenths / 10m;
            record.CvssV3Vector = best.Score;
            record.CvssRating = rating;
            record.Severity = (AdvisorySeverity)rating;
            record.SeverityBasis = AdvisorySeverityBasis.CvssV3;
        }
        else if (record.DatabaseSeverity is { } label)
        {
            record.Severity = (AdvisorySeverity)label;
            record.SeverityBasis = AdvisorySeverityBasis.DatabaseLabel;
        }
        else if (severities.Count > 0)
        {
            record.Severity = AdvisorySeverity.NotCalculated;
            record.SeverityBasis = AdvisorySeverityBasis.NotCalculated;
        }
        else
        {
            record.Severity = AdvisorySeverity.Unknown;
            record.SeverityBasis = AdvisorySeverityBasis.Absent;
        }
    }

    private static AdvisorySeverityEntry Severity(string id, int ordinal, int? affected, OsvSeverityDocument? s)
    {
        if (s is null) throw Invalid();
        var typeText = Text(s.Type, MaximumTypeLength);
        var type = typeText switch
        {
            "CVSS_V2" => AdvisorySeverityType.CvssV2, "CVSS_V3" => AdvisorySeverityType.CvssV3, "CVSS_V4" => AdvisorySeverityType.CvssV4,
            "Ubuntu" => AdvisorySeverityType.Ubuntu, _ => AdvisorySeverityType.Other
        };
        return new()
        {
            OsvId = id, SeverityOrdinal = ordinal, AffectedOrdinal = affected, Type = type, TypeText = type == AdvisorySeverityType.Other ? typeText : null,
            Score = Text(s.Score, MaximumValueLength), Source = s.Source is null ? null : Text(s.Source, MaximumTypeLength)
        };
    }

    private static AdvisoryReferenceType ReferenceType(string? type) => type switch
    {
        "ADVISORY" => AdvisoryReferenceType.Advisory, "ARTICLE" => AdvisoryReferenceType.Article, "DETECTION" => AdvisoryReferenceType.Detection,
        "DISCUSSION" => AdvisoryReferenceType.Discussion, "REPORT" => AdvisoryReferenceType.Report, "FIX" => AdvisoryReferenceType.Fix,
        "INTRODUCED" => AdvisoryReferenceType.Introduced, "GIT" => AdvisoryReferenceType.Git, "PACKAGE" => AdvisoryReferenceType.Package,
        "EVIDENCE" => AdvisoryReferenceType.Evidence, "WEB" => AdvisoryReferenceType.Web, _ => AdvisoryReferenceType.Other
    };

    private static bool IsCwe(string text) =>
        text.Length is > 4 and <= 32 && text.StartsWith("CWE-", StringComparison.Ordinal) && text.AsSpan(4).IndexOfAnyExceptInRange('0', '9') < 0;

    private static long Timestamp(string text) => OsvTimestamps.TryParse(text, out var nanos) ? nanos : throw Invalid();

    private static string Id(string? text)
    {
        var id = Text(text, MaximumIdLength);
        return id.Length == 0 || id.Any(char.IsControl) ? throw Invalid() : id;
    }

    // Required text within its bound that PostgreSQL can store as UTF-8.
    private static string Text(string? text, int maximum)
    {
        if (text is null) throw Invalid();
        if (text.Length > maximum) throw Bound();
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\0') throw Invalid();
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) i++;
            else if (char.IsSurrogate(c)) throw Invalid();
        }
        return text;
    }

    private static RecordRejectedException Invalid() => new(InvalidRecord);
    private static RecordRejectedException Bound() => new(RecordBound);

    private sealed class RecordRejectedException(string code) : Exception(code)
    {
        public string Code { get; } = code;
    }
}

internal sealed class OsvRecordDocument
{
    [JsonPropertyName("schema_version")] public string? SchemaVersion { get; set; }
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("modified")] public string? Modified { get; set; }
    [JsonPropertyName("published")] public string? Published { get; set; }
    [JsonPropertyName("withdrawn")] public string? Withdrawn { get; set; }
    [JsonPropertyName("aliases")] public List<string?>? Aliases { get; set; }
    [JsonPropertyName("related")] public List<string?>? Related { get; set; }
    [JsonPropertyName("upstream")] public List<string?>? Upstream { get; set; }
    [JsonPropertyName("summary")] public string? Summary { get; set; }
    [JsonPropertyName("details")] public string? Details { get; set; }
    [JsonPropertyName("severity")] public List<OsvSeverityDocument?>? Severity { get; set; }
    [JsonPropertyName("affected")] public List<OsvAffectedDocument?>? Affected { get; set; }
    [JsonPropertyName("references")] public List<OsvReferenceDocument?>? References { get; set; }
    [JsonPropertyName("database_specific")] public JsonElement? DatabaseSpecific { get; set; }
}

internal sealed class OsvSeverityDocument
{
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("score")] public string? Score { get; set; }
    [JsonPropertyName("source")] public string? Source { get; set; }
}

internal sealed class OsvAffectedDocument
{
    [JsonPropertyName("package")] public OsvPackageDocument? Package { get; set; }
    [JsonPropertyName("severity")] public List<OsvSeverityDocument?>? Severity { get; set; }
    [JsonPropertyName("ranges")] public List<OsvRangeDocument?>? Ranges { get; set; }
    [JsonPropertyName("versions")] public List<string?>? Versions { get; set; }
}

internal sealed class OsvPackageDocument
{
    [JsonPropertyName("ecosystem")] public string? Ecosystem { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("purl")] public string? Purl { get; set; }
}

internal sealed class OsvRangeDocument
{
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("repo")] public string? Repo { get; set; }
    [JsonPropertyName("events")] public List<OsvEventDocument?>? Events { get; set; }
}

internal sealed class OsvEventDocument
{
    [JsonPropertyName("introduced")] public string? Introduced { get; set; }
    [JsonPropertyName("fixed")] public string? Fixed { get; set; }
    [JsonPropertyName("last_affected")] public string? LastAffected { get; set; }
    [JsonPropertyName("limit")] public string? Limit { get; set; }
}

internal sealed class OsvReferenceDocument
{
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("url")] public string? Url { get; set; }
}

[JsonSerializable(typeof(OsvRecordDocument))]
[JsonSourceGenerationOptions(MaxDepth = 64)]
internal sealed partial class OsvJsonContext : JsonSerializerContext;
