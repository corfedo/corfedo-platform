using System.Collections.Frozen;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Hosting;

namespace Corfedo.Identity.OAuth.Validation;

internal static class ChannelResources
{
    /// <summary>The workspace's resources of an API or MCP channel; empty for any other channel.</summary>
    public static FrozenSet<string> Resources(this WorkspaceOriginSet origins, InvocationChannel channel) => channel switch
    {
        InvocationChannel.Api => origins.ApiResources,
        InvocationChannel.Mcp => origins.McpResources,
        _ => FrozenSet<string>.Empty
    };
}
