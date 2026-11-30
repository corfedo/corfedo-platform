using Corfedo.Features.Fleet.Serving;

namespace Corfedo.Testing.Hosting.Fleet;

/// <summary>Runs Fleet operator handlers directly over a test's context, with the request check the invoker applies first.</summary>
public static class FleetOperatorHandlers
{
    public static async Task<long> RunAsync(this ConfigureServingPolicyHandler handler, ServingPolicyConfiguration configuration, CancellationToken ct)
    {
        var request = new ConfigureServingPolicy { Configuration = configuration };
        request.Validate();
        return await handler.Handle(request, ct);
    }
}
