using System.Security.Cryptography.X509Certificates;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Engine;
using Corfedo.Features.Fleet.Nodes;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Security;
using Grpc.Core;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;

namespace Corfedo.Features.Fleet.Transport;

/// <summary>
/// Authenticates engine calls by the client certificate of their engine listener connection: an X.509-SVID
/// <c>/engine/&lt;role&gt;/&lt;node ID&gt;</c> under the current CA bundle, valid now, naming the request's node and, when the operation has one,
/// its role. A connection's identity is checked once per CA bundle generation, with the intermediates the node sent in the handshake. Refusals
/// are <see cref="StatusCode.Unauthenticated"/>.
/// </summary>
public sealed class EngineCallAuthentication(WorkloadCredentials credentials, TimeProvider time)
{
    private static readonly object Key = new();

    public EngineCaller Authenticate(ServerCallContext context, NodeIdentity? node, NodeRole? role = null)
    {
        var http = context.GetHttpContext();
        if (!http.Request.IsHttps || !EngineListenerMarker.IsEngine(http))
            throw Refused("Engine transport requires its configured HTTPS listener.");
        var now = time.GetUtcNow();
        var identity = Identity(http, now);
        if (node is null || identity.NodeId != node.NodeId || role is { } expected && (EngineNodeRole)expected != identity.Role)
            throw Refused("The engine certificate does not name this node or role.");
        if (identity.NotAfter <= now) throw Refused("The engine certificate has expired.");
        return new() { NodeId = identity.NodeId, Role = identity.Role, NotBefore = identity.NotBefore, NotAfter = identity.NotAfter };
    }

    private EngineIdentity Identity(HttpContext http, DateTimeOffset now)
    {
        var certificate = http.Connection.ClientCertificate ?? throw Refused("An engine client certificate is required.");
        var items = http.Features.Get<IConnectionItemsFeature>()!.Items;
        var generation = credentials.Trust.Generation;
        if (items.TryGetValue(Key, out var value) && value is Verified cached && ReferenceEquals(cached.Certificate, certificate)
            && cached.Generation == generation) return cached.Identity;
        var identity = EngineIdentity.Verify(credentials, certificate, EngineListenerMarker.ClientIntermediates(certificate),
            WorkloadCertificates.ClientAuthentication, now, out var problem) ?? throw Refused($"The engine certificate {problem}.");
        items[Key] = new Verified { Certificate = certificate, Generation = generation, Identity = identity };
        return identity;
    }

    private static RpcException Refused(string message) => new(new Status(StatusCode.Unauthenticated, message));

    private sealed record Verified
    {
        public required X509Certificate2 Certificate { get; init; }
        public required long Generation { get; init; }
        public required EngineIdentity Identity { get; init; }
    }
}
