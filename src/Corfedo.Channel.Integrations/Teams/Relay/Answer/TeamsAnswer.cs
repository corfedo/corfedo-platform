using Corfedo.Channel.Integrations.Deliveries.Answer;
using Corfedo.Contracts.Ai;
using Microsoft.Teams.Apps;
using Microsoft.Teams.Apps.Schema.Entities;

namespace Corfedo.Channel.Integrations.Teams.Relay.Answer;

/// <summary>One message of an answer in Teams: its text with citation marks and the cited sources it marks.</summary>
public sealed record TeamsAnswerMessage
{
    public required string Text { get; init; }
    public IReadOnlyList<AnswerSource> Sources { get; init; } = [];
}

/// <summary>
/// Answer content in Teams as Markdown, under the shared link rules (<see cref="AnswerMarkdown"/>). The answer marks each cited
/// source after its label as <c>[n]</c>, numbered as Web's Sources list numbers it, and the message carries a citation for each mark that links to the thread in Corfedo Web with the evidence open in the preview. Teams shows at most
/// <see cref="MaximumCitations"/> citations in a message, so later sources get no mark. Every answer message carries the AI label; none sets
/// Teams' feedback control.
/// </summary>
public static class TeamsAnswer
{
    public const int MaximumCitations = 20, MaximumNameLength = 80, MaximumAbstractLength = 160;

    /// <summary>The size of text in a message: Teams measures messages in UTF-16 bytes.</summary>
    public static int Size(string text) => text.Length * 2;

    /// <summary>
    /// The answer in messages of at most <paramref name="limit"/> bytes, with its citation marks; a block that cannot be split is replaced by
    /// <paramref name="replacement"/>.
    /// </summary>
    public static IReadOnlyList<TeamsAnswerMessage> Messages(string answer, IReadOnlyCollection<AiConversationEvidence> evidence, Uri origin, Guid conversationId,
        int limit, Func<ReplacedBlock, string> replacement)
    {
        var targets = AnswerMarkdown.Citations(answer);
        var sources = AnswerSources.Build(targets, evidence, origin, conversationId);
        // Sources are numbered by the first citation of each evidence key the conversation knows, as AnswerSources lists them.
        var known = evidence.Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        var keys = targets.Select(x => AnswerSources.Target(x).Key).Where(known.Contains).Distinct(StringComparer.Ordinal).ToList();
        int? Number(string target) => keys.IndexOf(AnswerSources.Target(target).Key) + 1 is var n and > 0 and <= MaximumCitations ? n : null;
        var text = AnswerMarkdown.Links(answer, Number);
        return [.. AnswerSplit.Split(text, limit, Size, replacement).Select(x => new TeamsAnswerMessage
        {
            Text = x.Markdown,
            Sources = [.. sources.Where(source => source.Index <= MaximumCitations && x.Markdown.Contains($"[{source.Index.ToString(System.Globalization.CultureInfo.InvariantCulture)}]", StringComparison.Ordinal))]
        })];
    }

    /// <summary>
    /// A message of an answer: its text in <paramref name="format"/>, the AI label and, unless <paramref name="entities"/> is false, its citations.
    /// </summary>
    public static MessageActivityInput Activity(string text, TextFormat format, IReadOnlyList<AnswerSource> sources, bool entities)
    {
        var message = new MessageActivityInput().WithText(text, format);
        if (!entities) return message;
        message.AddAIGenerated();
        foreach (var source in sources)
            message.AddCitation(source.Index, new CitationAppearance
            {
                Name = Cut(source.Text, MaximumNameLength), Url = new Uri(source.Url), Icon = CitationIcons.SourceCode,
                Abstract = Cut(source.Path is { } path ? $"{source.Repository} · {path}" : source.Repository, MaximumAbstractLength)
            });
        return message;
    }

    private static string Cut(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";
}
