using Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Versioning;

public readonly record struct OsvEvent
{
    public required AdvisoryEventKind Kind { get; init; }
    public required string Value { get; init; }
}

public sealed record OsvRange
{
    public required AdvisoryRangeType Type { get; init; }
    // In published order.
    public IReadOnlyList<OsvEvent> Events { get; init; } = [];
}

/// <summary>One affected entry of an advisory record, as stored.</summary>
public sealed record OsvEntry
{
    public required string OsvId { get; init; }
    public required int AffectedOrdinal { get; init; }
    public required DependencyEcosystem Ecosystem { get; init; }
    public IReadOnlyList<string> Versions { get; init; } = [];
    public IReadOnlyList<OsvRange> Ranges { get; init; } = [];
}

public enum EntryVerdict { NotAffected, Affected, Uncertain, NotEvaluable }

/// <summary>
/// The verdict of one entry for one version. An affected verdict names the range type that matched, or none when the
/// version is listed; an uncertain one names its reason. Not evaluable: only <c>GIT</c> ranges and no listed match.
/// </summary>
public readonly record struct EntryResult
{
    public required EntryVerdict Verdict { get; init; }
    public AdvisoryRangeType? RangeType { get; init; }
    public VulnerabilityUncertainReason? Reason { get; init; }

    public static readonly EntryResult NotAffected = new() { Verdict = EntryVerdict.NotAffected };
    public static readonly EntryResult Listed = new() { Verdict = EntryVerdict.Affected };
}

/// <summary>
/// OSV's evaluation of a version against an affected entry, following the schema's pseudocode: a listed version is
/// affected by ordinal equality without a comparer; each <c>SEMVER</c> or <c>ECOSYSTEM</c> range is evaluated on its own
/// by folding its events in version order, introduced <c>0</c> first and equal bounds in published order; a version must
/// lie below at least one <c>limit</c>; <c>GIT</c> ranges are never compared. The version is compared with each bound as a candidate,
/// so PEP 440 ignores its local label, and a version list also names it without that label. An unparseable bound or version makes its
/// range uncertain; nothing is coerced. The caller supplies the ecosystem's <see cref="AdvisoryOrdering"/>.
/// </summary>
public static class OsvEvaluation
{
    private const string BeginningOfTime = "0";
    private const string NoLimit = "*";

    public static EntryResult Evaluate(OsvEntry entry, string version, AdvisoryOrdering ordering)
    {
        if (ordering.Lists(entry.Versions, version)) return EntryResult.Listed;
        VulnerabilityUncertainReason? reason = null;
        var compared = false;
        foreach (var range in entry.Ranges)
        {
            if (range.Type == AdvisoryRangeType.Git) continue;
            compared = true;
            var scheme = Scheme(ordering, range);
            if (scheme.Parse(version) is not { } parsed)
            {
                reason ??= VulnerabilityUncertainReason.InstalledVersionInvalid;
                continue;
            }
            if (Prepare(range, scheme) is not { } prepared)
            {
                reason ??= VulnerabilityUncertainReason.AdvisoryBoundInvalid;
                continue;
            }
            if (prepared.Contains(bound => scheme.CompareCandidate(parsed, bound))) return new() { Verdict = EntryVerdict.Affected, RangeType = range.Type };
        }
        return reason is { } r ? new() { Verdict = EntryVerdict.Uncertain, Reason = r }
            : !compared && entry.Ranges.Count > 0 ? new() { Verdict = EntryVerdict.NotEvaluable }
            : EntryResult.NotAffected;
    }

    /// <summary>Entries of mapped packages from stored rows, with ranges and events in published order.</summary>
    public static IReadOnlyList<OsvEntry> Entries(IEnumerable<AdvisoryAffected> affected, IEnumerable<AdvisoryRange> ranges,
        IEnumerable<AdvisoryRangeEvent> events)
    {
        var eventsOf = events.ToLookup(x => (x.OsvId, x.AffectedOrdinal, x.RangeOrdinal));
        var rangesOf = ranges.ToLookup(x => (x.OsvId, x.AffectedOrdinal));
        return [.. affected.Where(x => x.Ecosystem is not null).Select(x => new OsvEntry
        {
            OsvId = x.OsvId, AffectedOrdinal = x.AffectedOrdinal, Ecosystem = x.Ecosystem!.Value, Versions = x.Versions,
            Ranges = [.. rangesOf[(x.OsvId, x.AffectedOrdinal)].OrderBy(r => r.RangeOrdinal).Select(r => new OsvRange
            {
                Type = r.Type,
                Events = [.. eventsOf[(r.OsvId, r.AffectedOrdinal, r.RangeOrdinal)].OrderBy(e => e.EventOrdinal).Select(e => new OsvEvent { Kind = e.Kind, Value = e.Value })]
            })]
        })];
    }

    /// <summary>The bounds an entry states, introduced <c>0</c> and unlimited limits excepted.</summary>
    public static IEnumerable<string> Bounds(OsvEntry entry) => entry.Ranges.Where(x => x.Type != AdvisoryRangeType.Git)
        .SelectMany(x => x.Events).Select(x => x.Value).Where(x => x is not BeginningOfTime and not NoLimit);

    private static VersionScheme Scheme(AdvisoryOrdering ordering, OsvRange range) => ordering.For(range.Type)
        ?? throw new InvalidOperationException($"No version ordering for {range.Type} ranges.");

    private static PreparedRange? Prepare(OsvRange range, VersionScheme scheme)
    {
        List<(AdvisoryEventKind Kind, object? Bound)> events = [];
        List<object?> limits = [];
        foreach (var e in range.Events)
        {
            if (e.Kind == AdvisoryEventKind.Introduced && e.Value == BeginningOfTime) events.Add((e.Kind, null));
            else if (e.Kind == AdvisoryEventKind.Limit && e.Value == NoLimit) limits.Add(null);
            else if (scheme.Parse(e.Value) is { } bound)
            {
                if (e.Kind == AdvisoryEventKind.Limit) limits.Add(bound);
                else events.Add((e.Kind, bound));
            }
            else return null;
        }
        // OrderBy is stable: equal bounds keep their published order.
        return new()
        {
            Events = [.. events.OrderBy(x => x.Bound, Comparer<object?>.Create((x, y) => x is null ? y is null ? 0 : -1 : y is null ? 1 : scheme.Compare(x, y)))],
            Limits = limits
        };
    }

    private sealed record PreparedRange
    {
        public required IReadOnlyList<(AdvisoryEventKind Kind, object? Bound)> Events { get; init; }
        // A null limit is unlimited.
        public required IReadOnlyList<object?> Limits { get; init; }

        // versus(bound) is the sign of (version - bound); a null bound is the beginning of time.
        public bool Contains(Func<object, int> versus)
        {
            if (Limits.Count > 0 && !Limits.Any(x => x is null || versus(x) < 0)) return false;
            var affected = false;
            foreach (var (kind, bound) in Events)
            {
                var c = bound is null ? 1 : versus(bound);
                switch (kind)
                {
                    case AdvisoryEventKind.Introduced when c >= 0: affected = true; break;
                    case AdvisoryEventKind.Fixed when c >= 0: affected = false; break;
                    case AdvisoryEventKind.LastAffected when c > 0: affected = false; break;
                }
            }
            return affected;
        }

    }
}
