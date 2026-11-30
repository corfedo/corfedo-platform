using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Tools;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Corfedo.Channel.Mcp;

/// <summary>
/// A tool of the shared catalog served over MCP: its arguments are read by the catalog's binder, and a result is the catalog's text without
/// citation keys as the only content. Reads that found nothing and names that did not resolve are tool errors.
/// </summary>
internal sealed class CatalogTool(ToolDefinition definition) : McpServerTool
{
    public override Tool ProtocolTool { get; } = ToolJson.Protocol(definition.Name, definition.Description, definition.Schema, new() { ReadOnlyHint = true });

    public override IReadOnlyList<object> Metadata { get; } = [];

    public override async ValueTask<CallToolResult> InvokeAsync(RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default)
    {
        var gateway = McpInvocation.Gateway(McpInvocation.Services(request));
        return await ToolCalls.CallAsync(gateway, definition.Name, ToolJson.Arguments(request), McpInvocation.Authority(request), cancellationToken) switch
        {
            ToolOutput output => new() { Content = [new TextContentBlock { Text = output.Render(null) }] },
            ToolUnread { Status: CodeReadStatus.Stale } stale => McpErrors.Stale(stale.CurrentRevision, request),
            ToolUnread { Status: CodeReadStatus.NotFound } => McpErrors.Failure(FailureCode.NotFound, request),
            ToolUnread => McpErrors.Failure(FailureCode.Unavailable, request),
            ToolUnresolved unresolved => McpErrors.Failure(unresolved.Ambiguous ? FailureCode.AmbiguousRepository : FailureCode.RepositoryNotFound, request,
                unresolved.Candidates),
            var other => throw new InvalidOperationException($"Unknown tool result {other.GetType().Name}.")
        };
    }

    /// <summary>The repository permissions the connection's scopes delegate.</summary>
    internal static RepositoryPermissions Delegated(IServiceProvider? services) => McpInvocation.Admitted(services).Permissions.Repository;
}
