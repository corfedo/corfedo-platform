using System.Globalization;
using System.Text.RegularExpressions;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Conversations;

/// <summary>
/// Resolves the <c>cite:</c> links of a run's answer, and citations written without a label (<c>[cite:cN]</c>), against the evidence of
/// its conversation, including evidence earlier runs returned. A target is a key, <c>cN</c>, optionally followed by a one-based line, <c>cN:L</c>,
/// or by inclusive lines, <c>cN:S-E</c> with E ≥ S; one line is the range from it to itself. The key is the cited
/// thing and lines only point into it, so lines that do not fit are fitted instead of unciting it: once a read recorded a file's line count, a
/// range starting inside the file ends at its last line and a range starting beyond it is dropped; lines on a repository or directory are
/// dropped; without a known count they are recorded as given. Each resolved target is recorded as a citation of the run; targets that are
/// malformed or name no evidence of the conversation are returned. A run reads at most the first 100 distinct targets, each kept to 64
/// characters. File versions cite alike (<see cref="MatchAsync"/>).
/// </summary>
internal static partial class AnswerCitations
{
    private const int MaximumKeys = 100, MaximumKeyLength = 64;

    [GeneratedRegex(@"\]\(\s*cite:([^\s)]*)\s*\)|\[cite:([^\s\]]*)\](?!\()", RegexOptions.CultureInvariant)]
    private static partial Regex Link();

    [GeneratedRegex(@"^c([1-9][0-9]{0,8})(?::([1-9][0-9]{0,8})(?:-([1-9][0-9]{0,8}))?)?$", RegexOptions.CultureInvariant)]
    private static partial Regex Target();

    public static IReadOnlyList<string> Keys(string text, int maximum = MaximumKeys) =>
    [
        .. Link().Matches(text).Select(x => x.Groups[1].Success ? x.Groups[1].Value : x.Groups[2].Value).Where(x => x.Length > 0)
            .Select(x => x.Length > MaximumKeyLength ? x[..MaximumKeyLength] : x).Distinct(StringComparer.Ordinal).Take(maximum)
    ];

    /// <summary>A citation target: the evidence ordinal and the optional lines.</summary>
    public static (int Ordinal, int? Start, int? End)? Parse(string target)
    {
        var match = Target().Match(target);
        if (!match.Success) return null;
        var ordinal = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        if (!match.Groups[2].Success) return (ordinal, null, null);
        var start = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var end = match.Groups[3].Success ? int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture) : start;
        return end >= start ? (ordinal, start, end) : null;
    }

    public static async Task<IReadOnlyList<string>> ResolveAsync(CorfedoDbContext db, Guid tenant, Guid conversation, Guid run, string answer,
        CancellationToken cancellationToken)
    {
        var (resolved, unresolved) = await MatchAsync(db, tenant, conversation, answer, MaximumKeys, cancellationToken);
        foreach (var (number, citation) in resolved.Index())
            db.EvidenceCitations.Add(new()
            {
                TenantId = tenant, ConversationId = conversation, RunId = run, Number = number, Ordinal = citation.Ordinal, StartLine = citation.Start,
                EndLine = citation.End
            });
        return unresolved;
    }

    /// <summary>
    /// The first <paramref name="maximum"/> distinct targets of <paramref name="text"/> resolved against the conversation's evidence, in order
    /// of first appearance with their lines fitted, and the targets that are malformed or name no evidence.
    /// </summary>
    public static async Task<(IReadOnlyList<(int Ordinal, int? Start, int? End)> Resolved, IReadOnlyList<string> Unresolved)> MatchAsync(CorfedoDbContext db,
        Guid tenant, Guid conversation, string text, int maximum, CancellationToken cancellationToken)
    {
        var keys = Keys(text, maximum);
        if (keys.Count == 0) return ([], []);
        var targets = keys.Select(x => (Text: x, Target: Parse(x))).ToArray();
        int[] ordinals = [.. targets.Where(x => x.Target is not null).Select(x => x.Target!.Value.Ordinal).Distinct()];
        var evidence = await db.ConversationEvidence.AsNoTracking()
            .Where(x => x.TenantId == tenant && x.ConversationId == conversation && ordinals.Contains(x.Ordinal))
            .ToDictionaryAsync(x => x.Ordinal, x => new { x.Kind, x.LineCount }, cancellationToken);
        List<(int, int?, int?)> resolved = [];
        List<string> unresolved = [];
        foreach (var (key, target) in targets)
        {
            if (target is not { } cited || !evidence.TryGetValue(cited.Ordinal, out var found))
            {
                unresolved.Add(key);
                continue;
            }
            var (start, end) = (cited.Start, cited.End);
            if (found.Kind != EvidenceKind.Source || start > found.LineCount) (start, end) = (null, null);
            else if (end > found.LineCount) end = found.LineCount;
            resolved.Add((cited.Ordinal, start, end));
        }
        return (resolved, unresolved);
    }
}
