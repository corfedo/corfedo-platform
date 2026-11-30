namespace Corfedo.Data.Entities.Intelligence;

// The advisory database a record comes from, by its ID prefix. Only databases whose licence permits redistribution are stored.
public enum AdvisorySource : short { Ghsa, Pysec, Go, Psf, Osv, Eef, Rustsec, Hsec, Gsd, Mal }
public enum AdvisoryLicence : short { CcBy40, Cc010, Apache20 }
public enum AdvisoryClassification : short { Vulnerability, Malware }
// CVSS v3.x qualitative rating of a computed base score; None is a score of 0.0.
public enum CvssRating : short { None, Low, Medium, High, Critical }
// The publisher's own label from database_specific.severity (MODERATE is Medium); values align with CvssRating.
public enum DatabaseSeverity : short { Low = 1, Medium = 2, High = 3, Critical = 4 }
// Effective severity: the CVSS rating, else the publisher label, else NotCalculated (only v4, v2 or other vectors), else Unknown.
public enum AdvisorySeverity : short { None, Low, Medium, High, Critical, NotCalculated, Unknown }
public enum AdvisorySeverityBasis : short { CvssV3, DatabaseLabel, NotCalculated, Absent }
public enum AdvisoryLinkKind : short { Alias, Related, Upstream }
// Git ranges hold commit hashes and are never compared as versions.
public enum AdvisoryRangeType : short { Semver, Ecosystem, Git }
public enum AdvisoryEventKind : short { Introduced, Fixed, LastAffected, Limit }
public enum AdvisorySeverityType : short { CvssV2, CvssV3, CvssV4, Ubuntu, Other }
public enum AdvisoryReferenceType : short { Advisory, Article, Detection, Discussion, Report, Fix, Introduced, Git, Package, Evidence, Web, Other }
public enum AdvisoryFeedOutcome : short { Applied, Excluded, Rejected }
public enum AdvisoryGroupState : short { Active, Merged }

/// <summary>
/// One OSV export directory synchronized as a feed, and the checkpoint of its last run. Modification keys are nanoseconds
/// since the Unix epoch; the timestamp columns are display copies.
/// </summary>
public sealed class AdvisoryFeed
{
    public string Feed { get; set; } = "";
    public DependencyEcosystem Ecosystem { get; set; }
    public bool Enabled { get; set; }
    public string? ListingETag { get; set; }
    public long? ListingGeneration { get; set; }
    public long? AppliedThroughNanos { get; set; }
    public DateTimeOffset? AppliedThrough { get; set; }
    public int ListedCount { get; set; }
    public int AppliedCount { get; set; }
    public int PendingCount { get; set; }
    public int ExcludedCount { get; set; }
    public int RejectedCount { get; set; }
    public DateTimeOffset? LastRunAt { get; set; }
    public DateTimeOffset? LastCompletedAt { get; set; }
    public string? LastError { get; set; }
    public int? ParserVersion { get; set; }
}

/// <summary>
/// A record listed by a feed and the outcome of its last evaluation. Applied entries carry the stored record's key;
/// Excluded and Rejected entries carry the listing row's key and have no stored record of their own.
/// </summary>
public sealed class AdvisoryFeedEntry
{
    public string Feed { get; set; } = "";
    public string OsvId { get; set; } = "";
    public long ModifiedNanos { get; set; }
    public AdvisoryFeedOutcome Outcome { get; set; }
    public string? Code { get; set; }
    public int ParserVersion { get; set; }
}

/// <summary>One OSV record as published, stored once whichever feed delivered it, with its normalized severity.</summary>
public sealed class AdvisoryRecord
{
    public string OsvId { get; set; } = "";
    public AdvisorySource Source { get; set; }
    public string? SchemaVersion { get; set; }
    public long ModifiedNanos { get; set; }
    public DateTimeOffset Modified { get; set; }
    public DateTimeOffset? Published { get; set; }
    public DateTimeOffset? Withdrawn { get; set; }
    public DateTimeOffset? UnlistedAt { get; set; }
    public string? Summary { get; set; }
    public string? Details { get; set; }
    public AdvisoryClassification Classification { get; set; }
    public AdvisorySeverity Severity { get; set; }
    public AdvisorySeverityBasis SeverityBasis { get; set; }
    public decimal? CvssV3Score { get; set; }
    public string? CvssV3Vector { get; set; }
    public CvssRating? CvssRating { get; set; }
    public DatabaseSeverity? DatabaseSeverity { get; set; }
    public int ParserVersion { get; set; }
}

/// <summary>An alias, related or upstream claim of a record, as published.</summary>
public sealed class AdvisoryRecordLink
{
    public string OsvId { get; set; } = "";
    public AdvisoryLinkKind Kind { get; set; }
    public string Target { get; set; } = "";
}

/// <summary>
/// An affected entry. Package-less entries (Git ranges only) have no ecosystem or name; Ecosystem is null when the OSV
/// ecosystem has no platform mapping. CanonicalName is the matching key; Name keeps the published form.
/// </summary>
public sealed class AdvisoryAffected
{
    public string OsvId { get; set; } = "";
    public int AffectedOrdinal { get; set; }
    public string? OsvEcosystem { get; set; }
    public string? EcosystemSuffix { get; set; }
    public DependencyEcosystem? Ecosystem { get; set; }
    public string? Name { get; set; }
    public string? CanonicalName { get; set; }
    public string? Purl { get; set; }
    public string[] Versions { get; set; } = [];
}

public sealed class AdvisoryRange
{
    public string OsvId { get; set; } = "";
    public int AffectedOrdinal { get; set; }
    public int RangeOrdinal { get; set; }
    public AdvisoryRangeType Type { get; set; }
    public string? Repo { get; set; }
}

/// <summary>A range event in published order.</summary>
public sealed class AdvisoryRangeEvent
{
    public string OsvId { get; set; } = "";
    public int AffectedOrdinal { get; set; }
    public int RangeOrdinal { get; set; }
    public int EventOrdinal { get; set; }
    public AdvisoryEventKind Kind { get; set; }
    public string Value { get; set; } = "";
}

/// <summary>A severity entry as published, for one affected entry or, without an affected ordinal, for the whole record.</summary>
public sealed class AdvisorySeverityEntry
{
    public string OsvId { get; set; } = "";
    public int SeverityOrdinal { get; set; }
    public int? AffectedOrdinal { get; set; }
    public AdvisorySeverityType Type { get; set; }
    public string? TypeText { get; set; }
    public string Score { get; set; } = "";
    public string? Source { get; set; }
}

public sealed class AdvisoryReference
{
    public string OsvId { get; set; } = "";
    public int ReferenceOrdinal { get; set; }
    public AdvisoryReferenceType Type { get; set; }
    public string Url { get; set; } = "";
}

public sealed class AdvisoryCwe
{
    public string OsvId { get; set; } = "";
    public string CweId { get; set; } = "";
}

/// <summary>
/// An alias group: a connected component of alias claims with an immutable identity. A merged group has no members and
/// names its survivor; a group split from another names it. Revision increases with every change in commit order.
/// </summary>
public sealed class AdvisoryGroup
{
    public long GroupId { get; set; }
    public string DisplayId { get; set; } = "";
    public AdvisoryGroupState State { get; set; }
    public long? MergedIntoGroupId { get; set; }
    public long? SplitFromGroupId { get; set; }
    public AdvisoryClassification Classification { get; set; }
    public bool Withdrawn { get; set; }
    public AdvisorySeverity Severity { get; set; }
    public AdvisorySeverityBasis SeverityBasis { get; set; }
    public decimal? CvssV3Score { get; set; }
    public CvssRating? CvssRating { get; set; }
    public DatabaseSeverity? DatabaseSeverity { get; set; }
    public string? SeverityOsvId { get; set; }
    public long Revision { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ChangedAt { get; set; }
}

/// <summary>A record ID or alias token and its group; every token belongs to exactly one active group.</summary>
public sealed class AdvisoryGroupMember
{
    public string Token { get; set; } = "";
    public long GroupId { get; set; }
}
