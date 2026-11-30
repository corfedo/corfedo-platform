using Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Versioning;

/// <summary>
/// Whether an entry's affected versions are known in full: comparable when every range other than <c>GIT</c> is modelled;
/// not comparable when a range has a bound the order does not accept, is ordered by another scheme, or a listed version has
/// a label; GIT-only when it has ranges and all of them are <c>GIT</c>; empty when it has no range and no listed version, so it
/// states no affected version and decides nothing.
/// </summary>
public enum EntryComparability { Comparable, NotComparable, GitOnly, Empty }

/// <summary>The versions an entry is known to affect, and whether they are all it affects.</summary>
public sealed record EntryVersions
{
    public required VersionSet Known { get; init; }
    public required EntryComparability Comparability { get; init; }
}

/// <summary>
/// The versions an advisory entry affects, as a set, by the event fold of <see cref="OsvEvaluation"/>: listed versions are
/// points; in each <c>SEMVER</c> or <c>ECOSYSTEM</c> range, introduced <c>0</c> is the beginning of the order, events are
/// sorted by bound with equal bounds in published order, inside a gap every event at or below it applies, at a bound
/// introduced and fixed apply and last_affected does not, and limits keep the versions below the largest limit; <c>GIT</c>
/// ranges are not compared. Ranges that cannot be modelled are left out of <see cref="EntryVersions.Known"/>. Nothing is
/// coerced.
/// </summary>
public static class AffectedVersions
{
    private const string BeginningOfTime = "0";
    private const string NoLimit = "*";

    public static EntryVersions Of(OsvEntry entry, AdvisoryOrdering ordering, VersionDomain domain)
    {
        List<VersionInterval> known = [];
        var comparable = true;
        foreach (var listed in entry.Versions)
        {
            if (domain.Labelled(listed)) comparable = false;
            else if (domain.Version(listed) is { } version) known.Add(VersionInterval.Point(version));
        }
        var compared = false;
        foreach (var range in entry.Ranges)
        {
            if (range.Type == AdvisoryRangeType.Git) continue;
            compared = true;
            if (ordering.For(range.Type) != domain.Scheme || Fold(range, domain) is not { } intervals) comparable = false;
            else known.AddRange(intervals);
        }
        return new()
        {
            Known = VersionSet.Of(domain, known),
            Comparability = !comparable ? EntryComparability.NotComparable
                : !compared && entry.Ranges.Count > 0 ? EntryComparability.GitOnly
                : entry.Ranges.Count == 0 && entry.Versions.Count == 0 ? EntryComparability.Empty : EntryComparability.Comparable
        };
    }

    // Null when a bound is not a version of the domain.
    private static List<VersionInterval>? Fold(OsvRange range, VersionDomain domain)
    {
        List<(AdvisoryEventKind Kind, VersionBound? Bound)> events = [];
        List<VersionBound?> limits = [];
        foreach (var e in range.Events)
        {
            if (e.Kind == AdvisoryEventKind.Introduced && e.Value == BeginningOfTime) events.Add((e.Kind, null));
            else if (e.Kind == AdvisoryEventKind.Limit && e.Value == NoLimit) limits.Add(null);
            else if (domain.Version(e.Value) is { } bound)
            {
                if (e.Kind == AdvisoryEventKind.Limit) limits.Add(bound);
                else events.Add((e.Kind, bound));
            }
            else return null;
        }
        // OrderBy is stable: equal bounds keep their published order.
        var sorted = events.OrderBy(x => x.Bound, Comparer<VersionBound?>.Create((x, y) => x is null ? y is null ? 0 : -1 : y is null ? 1 : domain.Compare(x, y))).ToArray();
        var state = false;
        foreach (var e in sorted.Where(x => x.Bound is null)) state = Apply(state, e.Kind, atBound: false);
        List<VersionInterval> result = [];
        VersionBound? previous = null;
        foreach (var at in sorted.Where(x => x.Bound is not null).GroupBy(x => x.Bound!, new SameBound(domain)))
        {
            if (state) result.Add(new(previous, false, at.Key, false));
            var point = at.Aggregate(state, (s, e) => Apply(s, e.Kind, atBound: true));
            if (point) result.Add(VersionInterval.Point(at.Key));
            state = at.Aggregate(state, (s, e) => Apply(s, e.Kind, atBound: false));
            previous = at.Key;
        }
        if (state) result.Add(new(previous, false, null, false));
        if (limits.Count == 0 || limits.Any(x => x is null)) return result;
        var largest = limits.OfType<VersionBound>().Aggregate((x, y) => domain.Compare(x, y) >= 0 ? x : y);
        return [.. VersionSet.Of(domain, result).Intersect(VersionSet.Of(domain, [new(null, false, largest, false)])).Intervals];
    }

    private static bool Apply(bool state, AdvisoryEventKind kind, bool atBound) => kind switch
    {
        AdvisoryEventKind.Introduced => true,
        AdvisoryEventKind.Fixed => false,
        AdvisoryEventKind.LastAffected => atBound && state,
        _ => state
    };

    private sealed class SameBound(VersionDomain domain) : IEqualityComparer<VersionBound>
    {
        public bool Equals(VersionBound? x, VersionBound? y) => domain.Compare(x!, y!) == 0;
        public int GetHashCode(VersionBound bound) => 0;
    }
}
