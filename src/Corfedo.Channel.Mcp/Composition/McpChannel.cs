using Corfedo.Contracts.Hosting;
using Corfedo.Troupe;
using Corfedo.Troupe.AspNetCore;

namespace Corfedo.Channel.Mcp.Composition;

/// <summary>
/// The MCP server on the Mcp channel: its error stage wraps channel admission, and its transport rules run once a request is admitted.
/// </summary>
public sealed class McpChannel : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Services(services => services.AddCorfedoMcp());
        component.Use(Stages.ApiErrors, application => application.UseMcpErrors());
        component.Use(Stages.Authorization, application => application.UseMcpTransport());
        component.Endpoints(endpoints => endpoints.MapCorfedoMcp());
    }
}
