using System.Globalization;
using System.Xml.Linq;
using Corfedo.Ai.Files;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Prompts;

/// <summary>
/// The per-run context appended before the user message as <c>&lt;run_context&gt;</c>, stored as a runtime note and replayed unchanged: the
/// current time, the time since the previous message, the source restriction, the selected context references with their typed identity and
/// the conversation's files with their current versions. Repositories appear by canonical name. Names, labels and quoted text are XML-escaped.
/// </summary>
internal static class RunContextNote
{
    /// <summary>Beyond this gap since the previous message, the note warns that repositories may have been reindexed.</summary>
    public static readonly TimeSpan ReindexNotice = TimeSpan.FromHours(1);
    /// <summary>Selected sources beyond this count are only counted; list_repositories lists them all.</summary>
    public const int MaximumListedRepositories = 20;
    /// <summary>Files beyond this count are only counted; files_list lists them all.</summary>
    public const int MaximumListedFiles = 20;
    private const string LimitedSources = "The user limited the sources to these repositories. list_repositories lists all of them.";
    /// <summary>The note's opening tag, which starts its text.</summary>
    public const string Element = "<run_context>";

    public static string Render(DateTimeOffset now, DateTimeOffset? previousMessage, IReadOnlyList<(long Id, string Name)>? repositories,
        IReadOnlyList<MessageContextReference> references, IReadOnlyDictionary<long, string> repositoryNames,
        IReadOnlyList<ConversationFileEntry>? files = null, int fileCount = 0)
    {
        var note = new XElement("run_context", new XElement("current_time", now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)));
        if (previousMessage is { } previous)
        {
            var elapsed = now - previous;
            note.Add(new XElement("since_previous_message", Duration(elapsed)
                + (elapsed > ReindexNotice ? "; repositories may have been reindexed since then, so re-read content before relying on it" : "")));
        }
        if (repositories is null) note.Add(new XElement("sources", "all repositories you can read"));
        else
        {
            var sources = new XElement("sources", new XElement("note", LimitedSources),
                repositories.Take(MaximumListedRepositories).Select(x => new XElement("repository", x.Name)));
            if (repositories.Count > MaximumListedRepositories)
                sources.Add(new XElement("more_repositories", new XAttribute("count", repositories.Count - MaximumListedRepositories)));
            note.Add(sources);
        }
        if (references.Count != 0) note.Add(new XElement("context_references", references.Select(x => Reference(x, repositoryNames))));
        if (files is { Count: > 0 })
        {
            var listed = new XElement("files", files.Take(MaximumListedFiles).Select(x => new XElement("file",
                new XAttribute("version", x.Version), new XAttribute("lines", x.LineCount), x.Path)));
            if (fileCount > MaximumListedFiles) listed.Add(new XElement("more_files", new XAttribute("count", fileCount - MaximumListedFiles)));
            note.Add(listed);
        }
        return PromptXml.Write(note);
    }

    // Each kind's identity as attributes; the content is the quoted text or search query, or else the label the user saw.
    private static XElement Reference(MessageContextReference reference, IReadOnlyDictionary<long, string> repositoryNames)
    {
        var element = new XElement("reference", new XAttribute("kind", reference.Kind switch
        {
            ContextReferenceKind.DiagramNode => "diagram_node",
            var kind => kind.ToString().ToLowerInvariant()
        }));
        void Add(string name, object? value) { if (value is { } set) element.Add(new XAttribute(name, set)); }
        Add("repository", reference.RepositoryId is { } repository ? repositoryNames.GetValueOrDefault(repository) : null);
        Add("revision", reference.Revision);
        Add("path", reference.Path);
        if (reference.StartLine is { } start) Add("lines", FormattableString.Invariant($"{start}-{reference.EndLine}"));
        Add("finding_id", reference.FindingId);
        Add("id", reference.AdvisoryId);
        Add("ecosystem", reference.Ecosystem?.ToString().ToLowerInvariant());
        Add("name", reference.PackageName);
        Add("version", reference.Version);
        Add("diagram", reference.Title);
        Add("from", reference.RunId is not null ? "your earlier answer" : reference.MessageId is not null ? "an earlier user message" : null);
        if (reference.CaseSensitive is { } caseSensitive) Add("case_sensitive", caseSensitive ? "true" : "false");
        element.Add(reference.Text ?? reference.Label);
        return element;
    }

    private static string Duration(TimeSpan elapsed) => elapsed switch
    {
        { TotalMinutes: < 1 } => "less than a minute",
        { TotalHours: < 1 } => $"{(int)elapsed.TotalMinutes} minutes",
        { TotalDays: < 1 } => $"{(int)elapsed.TotalHours} hours",
        _ => $"{(int)elapsed.TotalDays} days"
    };
}
