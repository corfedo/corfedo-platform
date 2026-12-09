using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Ai;

namespace Corfedo.Channel.Integrations.Deliveries.Answer;

/// <summary>
/// A cited source listed under an answer: its number, the text shown, the link that opens it and, for a citation card, the repository, the
/// path and the lines it points to.
/// </summary>
public sealed record AnswerSource
{
    public required int Index { get; init; }
    public required string Text { get; init; }
    public required string Url { get; init; }
    public required string Repository { get; init; }
    public string? Path { get; init; }
    public string? Lines { get; init; }
}

/// <summary>
/// The sources listed under an answer in a provider's conversation, as Web's Sources list shows the cited ones: each piece of evidence the
/// answer cites, in order of first citation, with the lines of its citations. The provider's Markdown rules find the citation targets outside
/// code; they resolve only against the evidence the conversation read returns, and a key it does not know is not listed. Each links to the conversation's thread in Corfedo Web with the evidence open in the preview: a file at its
/// revision and first cited lines, a directory, the repository root included, as a module, a repository without a preview. A finding and an advisory link to their Web pages.
/// </summary>
public static class AnswerSources
{
    /// <summary>The text of a repository the requester can no longer read, as Web shows it.</summary>
    public const string WithoutAccess = "Repository without access";

    /// <summary>The source line of an advisory, which belongs to no repository.</summary>
    public const string Advisory = "Security advisory";

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>The sources of the distinct citation <paramref name="targets"/> of an answer, in order of first appearance.</summary>
    public static IReadOnlyList<AnswerSource> Build(IReadOnlyList<string> targets, IReadOnlyCollection<AiConversationEvidence> evidence, Uri origin,
        Guid conversationId)
    {
        var known = evidence.GroupBy(x => x.Key).ToDictionary(x => x.Key, x => x.First());
        List<(AiConversationEvidence Evidence, List<(int Start, int End)> Lines)> cited = [];
        foreach (var target in targets)
        {
            var (key, start, end) = Target(target);
            if (!known.TryGetValue(key, out var item)) continue;
            var index = cited.FindIndex(x => x.Evidence.Key == key);
            if (index < 0) { cited.Add((item, [])); index = cited.Count - 1; }
            if (start is { } first && end is { } last && item.Kind == AiContextReferenceKind.Source && !cited[index].Lines.Contains((first, last)))
                cited[index].Lines.Add((first, last));
        }
        var thread = new Uri(origin, "threads/" + conversationId.ToString("D"));
        return [.. cited.Select((x, i) =>
        {
            var lines = x.Lines.Count == 0 ? null : string.Join(", ", x.Lines.Select(l => l.Start == l.End ? Number(l.Start) : $"{Number(l.Start)}–{Number(l.End)}"));
            var name = x.Evidence switch
            {
                { Kind: AiContextReferenceKind.Advisory, AdvisoryId: { } advisory } => advisory,
                { Kind: AiContextReferenceKind.Finding, FindingId: { } finding } => "Finding " + finding.ToString(CultureInfo.InvariantCulture),
                { Path: { Length: > 0 } path } => path[(path.TrimEnd('/').LastIndexOf('/') + 1)..],
                _ => x.Evidence.RepositoryName ?? WithoutAccess
            };
            return new AnswerSource
            {
                Index = i + 1, Text = lines is null ? name : $"{name}:{lines}", Url = Link(origin, thread, x.Evidence, x.Lines.Count > 0 ? x.Lines[0] : null),
                Repository = x.Evidence.Kind == AiContextReferenceKind.Advisory ? Advisory : x.Evidence.RepositoryName ?? WithoutAccess,
                Path = x.Evidence.Path is { Length: > 0 } ? x.Evidence.Path : null, Lines = lines is null ? null : "Lines " + lines
            };
        })];
    }

    /// <summary>A citation target's key and lines: <c>c7:40-58</c> is <c>c7</c> with lines 40 to 58, <c>c7:40</c> with line 40 alone.</summary>
    public static (string Key, int? Start, int? End) Target(string target)
    {
        var parts = target.Split(':', 2);
        if (parts.Length == 1) return (target, null, null);
        var lines = parts[1].Split('-');
        var start = int.Parse(lines[0], CultureInfo.InvariantCulture);
        var end = lines.Length > 1 ? int.Parse(lines[1], CultureInfo.InvariantCulture) : start;
        return end >= start ? (parts[0], start, end) : (parts[0], null, null);
    }

    // A finding's or an advisory's Web page; otherwise the thread with the evidence open: Web's reference token of a file or directory, the kind
    // then base64url of its identity as JSON.
    private static string Link(Uri origin, Uri thread, AiConversationEvidence evidence, (int Start, int End)? lines)
    {
        if (evidence is { Kind: AiContextReferenceKind.Advisory, AdvisoryId: { } advisory })
            return new Uri(origin, "security/advisories/" + Uri.EscapeDataString(advisory)).AbsoluteUri;
        var repository = evidence.RepositoryId?.ToString(CultureInfo.InvariantCulture) ?? "";
        if (evidence is { Kind: AiContextReferenceKind.Finding, FindingId: { } finding })
            return new Uri(origin, $"security/findings/{repository}/{finding.ToString(CultureInfo.InvariantCulture)}").AbsoluteUri;
        string? token = evidence switch
        {
            { Kind: AiContextReferenceKind.Source, Path: { Length: > 0 } path } => "source." + Base64Url(new Identity
            {
                R = repository, P = path, L = lines is { } l ? [l.Start, l.End] : null, C = evidence.Revision
            }),
            // Web reads a directory without trailing slashes, the repository root (an empty path or ".") as the empty path.
            { Kind: AiContextReferenceKind.Directory, Path: { } directory } =>
                "directory." + Base64Url(new Identity { R = repository, P = directory == "." ? "" : directory.TrimEnd('/'), C = evidence.Revision }),
            _ => null
        };
        return token is null ? thread.AbsoluteUri : thread.AbsoluteUri + "?preview=" + token;
    }

    private static string Base64Url(Identity identity) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(identity, Json))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    // The identity fields of Web's preview tokens.
    private sealed class Identity
    {
        [JsonPropertyName("r")] public string R { get; init; } = "";
        [JsonPropertyName("p")] public string? P { get; init; }
        [JsonPropertyName("l")] public int[]? L { get; init; }
        [JsonPropertyName("c")] public string? C { get; init; }
    }
}
