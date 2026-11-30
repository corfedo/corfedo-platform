using Corfedo.Features.Fleet.Transport;
using Corfedo.Host.Transport;
using Corfedo.Runtime.Hosting;
using Grpc.AspNetCore.Server;
using Grpc.Core;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;

namespace Corfedo.Host.Tests.Transport;

/// <summary>The engine listener answers only the engine services' routes; other listeners leave every route to the pipeline.</summary>
public sealed class EngineListenerRoutesTests
{
    [Theory]
    [InlineData(true, "engine", true)] [InlineData(true, "health", false)] [InlineData(true, "operation", false)] [InlineData(true, null, false)]
    [InlineData(false, "health", true)] [InlineData(false, null, true)]
    public async Task Engine_listener_connections_reach_only_engine_routes(bool engine, string? route, bool passed)
    {
        var http = new DefaultHttpContext();
        var items = new Dictionary<object, object?>();
        if (engine) EngineListenerMarker.Mark(items);
        http.Features.Set<IConnectionItemsFeature>(new ConnectionItems { Items = items });
        if (route is not null) http.SetEndpoint(new Endpoint(_ => Task.CompletedTask, route switch
        {
            "engine" => new EndpointMetadataCollection(new GrpcMethodMetadata(typeof(EngineFleetEndpoint),
                new Method<string, string>(MethodType.Unary, "corfedo.engine", "Probe", Marshallers.StringMarshaller, Marshallers.StringMarshaller))),
            "operation" => new EndpointMetadataCollection(new GrpcMethodMetadata(typeof(OperationEndpoint),
                new Method<string, string>(MethodType.Unary, "corfedo.operations.Operations", "probe", Marshallers.StringMarshaller, Marshallers.StringMarshaller))),
            _ => EndpointMetadataCollection.Empty
        }, route));
        var reached = false;
        await EngineListener.AdmitAsync(http, _ => { reached = true; return Task.CompletedTask; });
        Assert.Equal(passed, reached);
        Assert.Equal(passed ? StatusCodes.Status200OK : StatusCodes.Status404NotFound, http.Response.StatusCode);
    }

    private sealed class ConnectionItems : IConnectionItemsFeature
    {
        public required IDictionary<object, object?> Items { get; set; }
    }
}
