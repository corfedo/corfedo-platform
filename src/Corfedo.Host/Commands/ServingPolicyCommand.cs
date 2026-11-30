using System.Text.Json;
using Corfedo.Features.Fleet.Serving;
using Corfedo.Features.Fleet.Composition;

namespace Corfedo.Host.Commands;

/// <summary>
/// <c>serving-policy configure</c>: makes the policy in the file the installation's serving policy. A file that names no
/// <c>ExpectedRevision</c> declares the policy, so the command can be repeated: an equal policy keeps its revision.
/// </summary>
public static class ServingPolicyCommand
{
    public static async Task RunAsync(string configurationPath, CancellationToken ct)
    {
        var configuration = JsonSerializer.Deserialize<ServingPolicyConfiguration>(await File.ReadAllTextAsync(configurationPath, ct))
            ?? throw new InvalidOperationException("Serving policy configuration is required.");
        var revision = await OperatorCommand.InvokeAsync("serving-policy configure", OperatorFleet.Register,
            new ConfigureServingPolicy { Configuration = configuration }, ct);
        Console.WriteLine($"Serving policy committed at revision {revision}; Control replicas reevaluate durable demand without restart.");
    }
}
