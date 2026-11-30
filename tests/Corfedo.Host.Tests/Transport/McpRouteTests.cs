using Corfedo.Host.Tests.Architecture;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Corfedo.Host.Tests.Transport;

/// <summary>
/// Every profile that serves MCP maps GET and DELETE on the MCP path itself. Otherwise a profile with the Web client answers them from its
/// fallback with 404, which MCP clients read as an expired session.
/// </summary>
[Trait("Category", "Unit")]
public sealed class McpRouteTests(ComposedProfiles profiles) : IClassFixture<ComposedProfiles>
{
    [Fact]
    public void Profiles_serving_mcp_map_its_unsupported_methods()
    {
        var serving = profiles.Result.Profiles.Select(profile => (Name: profile.Profile!.Name, Endpoints: profile.AspNetManifest?.Endpoints
            .Select(entry => entry.Endpoint).OfType<RouteEndpoint>().Where(endpoint => endpoint.RoutePattern.RawText?.Trim('/') == "mcp").ToArray() ?? []))
            .Where(profile => profile.Endpoints.Any(endpoint => Methods(endpoint).Contains(HttpMethods.Post))).ToArray();
        Assert.Contains(serving, profile => profile.Name == "combined");
        Assert.All(serving, profile => Assert.Equal([HttpMethods.Delete, HttpMethods.Get],
            profile.Endpoints.Where(endpoint => endpoint.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName == "mcpMethodNotAllowed")
                .SelectMany(Methods).Order()));
    }

    private static IReadOnlyList<string> Methods(Endpoint endpoint) => endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [];
}
