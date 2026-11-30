using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Tools.Arguments;
using Corfedo.Tools.Records;
using Corfedo.Tools.Search;
using Corfedo.Tools.Text;

namespace Corfedo.Tools.Code;

/// <summary>list_tree over the tree operation.</summary>
internal static class TreeTool
{
    public static async Task<ToolResult> ListAsync(IGateway gateway, ListTreeArguments arguments, InvocationAuthority authority, CancellationToken cancellationToken)
    {
        var directory = (arguments.Directory ?? "").Trim('/');
        var response = await gateway.InvokeAsync(new ListCodeTreeRequest
        {
            Repository = new() { Repository = arguments.Repository, Revision = arguments.Revision },
            Directory = directory,
            PageSize = arguments.Limit ?? TreeLimits.DefaultEntries,
            Continuation = arguments.Continuation
        }, authority, cancellationToken);

        if (FileTool.Unread(response.Status, response.CurrentRevision) is { } unread) return unread;
        var reasons = (response.Execution?.PartialReasons ?? []).Distinct().Select(x => SearchTool.Words(x.ToString())).ToArray();

        return new ToolOutput
        {
            ResultCount = response.Entries.Count,
            Items =
            [
                new()
                {
                    Kind = ToolItemKind.Directory,
                    RepositoryId = response.RepositoryId,
                    Repository = response.Repository,
                    Revision = response.Revision,
                    Path = directory
                }
            ],
            Render = keys => ToolText.Tree(keys?[0], response.Repository, Revisions.Short(response.Revision), directory,
                [.. response.Entries.Select(x => new ToolText.Entry { Path = x.Path, Directory = x.Directory, Size = (long)x.SizeBytes })],
                reasons.Length == 0 ? null : $"partial ({string.Join("; ", reasons)})", response.Continuation),
            Record = refs => new ListTreeResult
            {
                Ref = refs[0],
                Repository = response.Repository,
                Revision = Revisions.Short(response.Revision),
                Path = directory,
                Status = reasons.Length == 0 ? TreeStatus.Complete : TreeStatus.Partial,
                Causes = reasons,
                Entries = [.. response.Entries.Select(x => new TreeEntry
                {
                    Path = x.Path,
                    Directory = x.Directory,
                    Size = x.Directory ? null : (long)x.SizeBytes
                })],
                Continuation = response.Continuation
            }
        };
    }
}
