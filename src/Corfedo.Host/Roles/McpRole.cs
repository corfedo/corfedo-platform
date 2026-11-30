using Corfedo.Channel.Mcp.Composition;
using Corfedo.Host.Process;
using Corfedo.Host.Transport;
using Corfedo.Identity.Composition;
using Corfedo.Troupe;

namespace Corfedo.Host.Roles;

/// <summary>The MCP server: the Mcp channel and its bearer token validation.</summary>
public sealed class McpRole : IRole
{
    public static string Name => "mcp";
    public void Compose(IRoleBuilder role) =>
        role.Requires<PlatformProcess>().Requires<McpChannel>().Requires<McpTokenValidation>().Requires<McpCalls>();
}
