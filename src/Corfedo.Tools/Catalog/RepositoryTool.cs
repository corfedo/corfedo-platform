using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Tools.Arguments;
using Corfedo.Tools.Records;
using Corfedo.Tools.Text;

namespace Corfedo.Tools.Catalog;

/// <summary>list_repositories over the repository choices.</summary>
internal static class RepositoryTool
{
    public const int PageSize = 50;

    // Repositories the caller can access, after their total and this page's positions, each with the ref, short revision and commit date it
    // serves when it has a serving build. Its results carry no items.
    public static async Task<ToolResult> ListAsync(IGateway gateway, ListRepositoriesArguments arguments, InvocationAuthority authority,
        CancellationToken cancellationToken)
    {
        var response = await gateway.InvokeAsync(new ListRepositoryChoicesRequest
        {
            Query = arguments.Query,
            Cursor = arguments.Continuation,
            Limit = PageSize
        }, authority, cancellationToken);

        ToolText.Repository[] repositories = [.. response.Repositories.Select(x => new ToolText.Repository
        {
            Name = x.Name,
            CodeReadable = x.CodeReadable,
            Ref = x.IndexedRef,
            Revision = x.IndexedRef is null ? null : Revisions.Short(x.Commit),
            CommittedAt = x.CommittedAt
        })];

        return new ToolOutput
        {
            ResultCount = repositories.Length,
            Items = [],
            Render = _ => ToolText.Repositories(repositories, response.Total, response.Start, response.NextCursor),
            Record = _ => new ListRepositoriesResult
            {
                Total = response.Total,
                Start = response.Start,
                Continuation = response.NextCursor,
                Repositories = [.. repositories.Select(x => new RepositoryRecord
                {
                    Name = x.Name,
                    CodeReadable = x.CodeReadable,
                    IndexedRef = x.Ref,
                    Revision = x.Revision,
                    Committed = x.Ref is null ? null : x.CommittedAt
                })]
            }
        };
    }
}
