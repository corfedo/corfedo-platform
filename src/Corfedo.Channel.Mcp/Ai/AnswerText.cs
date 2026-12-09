using System.Globalization;
using System.Text.RegularExpressions;
using Corfedo.Contracts.Ai;

namespace Corfedo.Channel.Mcp.Ai;

/// <summary>
/// Renders an answer's <c>cite:</c> links as locations a coding agent can read. A link is <c>[label](cite:cN)</c>,
/// <c>[label](cite:cN:S-E)</c> or, for one line, <c>[label](cite:cN:L)</c>, or the same target without a label as <c>[cite:cN]</c>. A labelled
/// link becomes <c>label (location)</c> and a bare one the location, where a location is <c>owner/repo/path:S-E</c>, <c>owner/repo/path:L</c>
/// for one line, <c>owner/repo/dir/</c>, <c>owner/repo</c>, <c>owner/repo finding F</c> or <c>advisory A</c>. A link whose key the citations do not name keeps its label, and a bare one stays as written.
/// </summary>
public static partial class AnswerText
{
    [GeneratedRegex(@"\[([^\[\]]*)\]\(\s*cite:([^\s)]*)\s*\)|\[cite:([^\s\]]*)\](?!\()", RegexOptions.CultureInvariant)]
    private static partial Regex Link();

    [GeneratedRegex(@"^(c[1-9][0-9]{0,8})(?::([1-9][0-9]{0,8})(?:-([1-9][0-9]{0,8}))?)?$", RegexOptions.CultureInvariant)]
    private static partial Regex Target();

    public static string Render(string answer, IReadOnlyList<AiConversationEvidence> citations)
    {
        var keyed = citations.ToDictionary(x => x.Key, StringComparer.Ordinal);
        return Link().Replace(answer, match =>
        {
            var labelled = match.Groups[2].Success;
            var target = Target().Match(labelled ? match.Groups[2].Value : match.Groups[3].Value);
            if (!target.Success || !keyed.TryGetValue(target.Groups[1].Value, out var citation)) return labelled ? match.Groups[1].Value : match.Value;
            int? start = target.Groups[2].Success ? int.Parse(target.Groups[2].Value, CultureInfo.InvariantCulture) : null;
            var end = target.Groups[3].Success ? int.Parse(target.Groups[3].Value, CultureInfo.InvariantCulture) : start;
            if (end < start) return labelled ? match.Groups[1].Value : match.Value;
            var location = Location(citation, start, end);
            return labelled && match.Groups[1].Value.Length > 0 ? $"{match.Groups[1].Value} ({location})" : location;
        });
    }

    private static string Location(AiConversationEvidence citation, int? start, int? end)
    {
        if (citation.Kind == AiContextReferenceKind.Advisory) return "advisory " + citation.AdvisoryId;
        var name = citation.RepositoryName;
        // A canonical name starts with its host, which tools accept without it.
        var repository = citation.RepositoryId is not { } id ? "repository"
            : name is null ? "repository " + id.ToString(CultureInfo.InvariantCulture)
            : name.IndexOf('/') is var slash and > 0 ? name[(slash + 1)..] : name;
        var path = (citation.Path ?? "").Trim('/');
        return citation.Kind switch
        {
            AiContextReferenceKind.Repository => repository,
            AiContextReferenceKind.Directory => path.Length == 0 ? repository + "/" : $"{repository}/{path}/",
            AiContextReferenceKind.Finding => $"{repository} finding {citation.FindingId?.ToString(CultureInfo.InvariantCulture)}",
            _ => $"{repository}/{path}" + (start is not { } s ? "" : end == s ? $":{s}" : $":{s}-{end}")
        };
    }
}
