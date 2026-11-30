using Corfedo.Contracts.Execution;
using Corfedo.Testing.Hosting.Identity.OAuth;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Hosting.Search;

namespace Corfedo.Testing.Hosting.Mcp;

/// <summary>The <c>mcp</c> profile over the fixture's Gateway, which the test hosts in process or behind the operation transport.</summary>
public static class McpTestServer
{
    public static async Task<ApiServer> StartAsync(OAuthWorld world, SearchWorld.CallFixture f, bool remote,
        DatabaseCommandCapture? ingress = null) => await StartAsync(world, f.Serving.Forge, remote, ingress);

    public static async Task<ApiServer> StartAsync(OAuthWorld world, ForgeTestFixture forge, bool remote,
        DatabaseCommandCapture? ingress = null, IGateway? gatewayOverride = null)
    {
        // The ingress capture counts commands of HTTP requests; credential reloads the change feed starts are background work.
        ingress?.ScopeToRequests();
        return await world.StartApiAsync(resource: OAuthWorld.McpUri, overrides: builder =>
        {
            builder.ReplaceGateway(PlatformRole.Mcp, gatewayOverride ?? forge.Gateway(remote, InvocationChannel.Mcp));
            if (ingress is not null) builder.InterceptProductDatabase(ingress);
        });
    }
}
