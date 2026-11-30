using Corfedo.Ai.Providers.Catalog;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Providers.Connectivity;

/// <summary>The endpoints a connection's model calls and model list go to.</summary>
public static class ProviderEndpoints
{
    /// <summary>The base URL of a protocol's model calls: the connection's endpoint followed by its resource path and the protocol's path.</summary>
    public static string ModelCalls(AiProviderSettings settings, AiProviderProtocolKind protocol, ProviderEgress egress)
    {
        var service = ProviderServices.Of(settings.Kind);
        var endpoint = service.ProtocolEndpoints.TryGetValue(protocol, out var host) ? egress.Endpoint(settings.Kind) ?? host(settings)
            : Endpoint(service, settings, egress);
        return endpoint.TrimEnd('/') + service.ResourcePath?.Invoke(settings) + service.ProtocolPaths.GetValueOrDefault(protocol, "");
    }

    /// <summary>The base URL the service's model list is read from, followed by the connection's resource path.</summary>
    public static string ModelList(AiProviderSettings settings, ProviderEgress egress)
    {
        var service = ProviderServices.Of(settings.Kind);
        var endpoint = service.ModelListBase is { } list ? egress.Endpoint(settings.Kind) ?? list(settings) : Endpoint(service, settings, egress);
        return service.ResourcePath is { } path ? endpoint.TrimEnd('/') + path(settings) : endpoint;
    }

    /// <summary>Rejects settings whose entered endpoint the deployment's egress mode does not allow when a connection is saved.</summary>
    public static void RequireAllowed(AiProviderSettings settings, ProviderEgress egress)
    {
        if (ProviderServices.Of(settings.Kind).SettingsEndpoint?.Invoke(settings) is { } endpoint) egress.RequireAllowed(new Uri(endpoint));
    }

    // The settings' entered endpoint, else the deployment's override for the service, else the service's endpoint.
    private static string Endpoint(ProviderService service, AiProviderSettings settings, ProviderEgress egress) =>
        service.SettingsEndpoint?.Invoke(settings) ?? egress.Endpoint(settings.Kind) ?? service.ServiceEndpoint?.Invoke(settings)
        ?? throw new InvalidOperationException("A provider service has a settings endpoint or a service endpoint.");
}
