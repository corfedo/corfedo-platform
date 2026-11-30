namespace Corfedo.Data.Entities.Weaknesses;

// The CWE list's entry kinds and MITRE's maturity statuses; deprecated and obsolete entries stay so their IDs resolve.
public enum WeaknessKind : short { Weakness, Grouping, View }
public enum WeaknessStatus : short { Stable, Usable, Draft, Incomplete, Obsolete, Deprecated }

/// <summary>
/// The installation's copy of MITRE's CWE list: the imported release and the checkpoint of its last run. One row.
/// LastModified is the archive's HTTP Last-Modified value, sent back to make the next download conditional.
/// </summary>
public sealed class WeaknessCatalogue
{
    public string Source { get; set; } = "";
    public string? Version { get; set; }
    public DateOnly? ReleaseDate { get; set; }
    public string? LastModified { get; set; }
    public int EntryCount { get; set; }
    public DateTimeOffset? LastRunAt { get; set; }
    public DateTimeOffset? LastCompletedAt { get; set; }
    public string? LastError { get; set; }
}

/// <summary>One CWE entry of the imported release, keyed by its ID in advisory form (CWE-79).</summary>
public sealed class WeaknessEntry
{
    public string CweId { get; set; } = "";
    public WeaknessKind Kind { get; set; }
    public string Name { get; set; } = "";
    // The weakness description, the category summary or the view objective, with whitespace collapsed.
    public string? Summary { get; set; }
    public WeaknessStatus Status { get; set; }
}
