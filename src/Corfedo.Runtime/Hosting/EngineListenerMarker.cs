using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;

namespace Corfedo.Runtime.Hosting;

/// <summary>
/// Marks the connections accepted by the engine listener, so engine endpoints answer only requests that arrived on it, and keeps the
/// intermediate certificates a client sent in the handshake, so its certificate can be checked again after the CA bundle changes.
/// </summary>
public static class EngineListenerMarker
{
    private static readonly object Marker = new();
    private static readonly ConditionalWeakTable<X509Certificate2, IReadOnlyList<X509Certificate2>> Intermediates = new();

    /// <summary>Marks a connection as accepted by the engine listener.</summary>
    public static void Mark(IDictionary<object, object?> connectionItems) => connectionItems[Marker] = true;

    /// <summary>Whether the request arrived on the engine listener.</summary>
    public static bool IsEngine(HttpContext http) => http.Features.Get<IConnectionItemsFeature>()?.Items.ContainsKey(Marker) == true;

    /// <summary>
    /// Keeps the intermediate certificates a client sent with <paramref name="certificate"/> in the handshake, for as long as the certificate
    /// instance lives. Kestrel exposes the instance it validated as the connection's client certificate.
    /// </summary>
    public static void KeepIntermediates(X509Certificate2 certificate, IReadOnlyList<X509Certificate2> intermediates) =>
        Intermediates.AddOrUpdate(certificate, intermediates);

    /// <summary>The intermediate certificates the client sent with <paramref name="certificate"/>; empty when none were kept.</summary>
    public static IReadOnlyList<X509Certificate2> ClientIntermediates(X509Certificate2 certificate) =>
        Intermediates.TryGetValue(certificate, out var intermediates) ? intermediates : [];
}
