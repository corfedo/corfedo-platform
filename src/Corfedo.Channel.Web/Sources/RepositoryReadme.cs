using System.Text.RegularExpressions;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;

namespace Corfedo.Channel.Web;

/// <summary>
/// The README of a repository's published build: the root entry named README without an extension or with a Markdown or text one, a
/// Markdown README first, else the first in tree order. The tree and file reads are the code browser's, so code read permission applies
/// as it does to them.
/// </summary>
internal static partial class RepositoryReadme
{
    public static async Task<BrowserRepositoryReadme> ReadAsync(IGateway gateway, InvocationAuthority authority, long repositoryId, string? publishedCommit,
        CancellationToken cancellationToken)
    {
        if (publishedCommit is null) return new() { Status = BrowserReadmeStatus.NotPublished };
        var entries = new List<CodeTreeEntry>();
        string? continuation = null;
        do
        {
            var page = await gateway.InvokeAsync(new ListCodeTreeRequest { Repository = new() { RepositoryId = repositoryId, Revision = publishedCommit },
                PageSize = CodeReadLimits.MaximumPageSize, Continuation = continuation }, authority, cancellationToken);
            // A listing that stopped early may leave out the README.
            if (page.Status != CodeReadStatus.Found || (page.Continuation is null && page.Execution?.PartialReasons.Count > 0))
                return new() { Status = BrowserReadmeStatus.Unreadable, Revision = publishedCommit };
            entries.AddRange(page.Entries);
            continuation = page.Continuation;
        } while (continuation is not null);
        if (Of(entries) is not { } readme) return new() { Status = BrowserReadmeStatus.NotFound, Revision = publishedCommit };
        var file = await gateway.InvokeAsync(new ReadCodeFileRequest { File = new() { RepositoryId = repositoryId, Path = readme.Path, Revision = publishedCommit } },
            authority, cancellationToken);
        return file.Status == CodeReadStatus.Found
            ? new() { Status = BrowserReadmeStatus.Found, Revision = publishedCommit, File = BrowserSearchMapping.File(file) }
            : new() { Status = BrowserReadmeStatus.Unreadable, Revision = publishedCommit };
    }

    public static CodeTreeEntry? Of(IEnumerable<CodeTreeEntry> entries)
    {
        var files = entries.Where(x => !x.Directory && Name().IsMatch(x.Path)).ToArray();
        return files.FirstOrDefault(x => Markdown().IsMatch(x.Path)) ?? files.FirstOrDefault();
    }

    [GeneratedRegex(@"^readme(\.(md|markdown|mdown|mkdn|txt|rst|adoc))?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Name();

    [GeneratedRegex(@"\.(md|markdown|mdown|mkdn)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Markdown();
}
