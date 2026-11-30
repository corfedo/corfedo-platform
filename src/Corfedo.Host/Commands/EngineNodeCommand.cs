using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Features.Fleet;
using Corfedo.Features.Fleet.Nodes;
using Corfedo.Contracts.Execution;
using Corfedo.Features.Fleet.Composition;
using Corfedo.Host.Composition;
using Corfedo.Runtime.Configuration;

namespace Corfedo.Host.Commands;

/// <summary>
/// <c>engine-node revoke|drain|resume|status</c> with a configuration file <c>{"NodeId": "…"}</c>: revokes an engine node's certificates
/// issued before now and its current registration, prepares a search node for removal, cancels that, or reports the node. Each prints
/// the node's status. Whether a copy on another node is ready is judged with the timings of <c>Fleet:Policy</c>, which the command reads
/// from its environment as Control does.
/// </summary>
public static class EngineNodeCommand
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static async Task RunAsync(string action, string path, CancellationToken ct)
    {
        var nodeId = JsonSerializer.Deserialize<NodeConfiguration>(await File.ReadAllTextAsync(path, ct), Json)?.NodeId
            ?? throw new InvalidOperationException("The engine node configuration requires NodeId.");
        var policy = Settings.Bind<FleetPolicy>(PlatformConfiguration.FromEnvironment());
        ISystemOperation<EngineNodeStatus> operation = action switch
        {
            "revoke" => new RevokeEngineNode { NodeId = nodeId },
            "drain" => new DrainEngineNode { NodeId = nodeId },
            "resume" => new ResumeEngineNode { NodeId = nodeId },
            _ => new ReadEngineNodeStatus { NodeId = nodeId }
        };
        var status = await OperatorCommand.InvokeAsync("engine-node " + action, services =>
        {
            OperatorFleet.Register(services);
            services.AddSingleton(policy);
        }, operation, ct);
        Console.Out.WriteLine(JsonSerializer.Serialize(status, Json));
    }

    private sealed record NodeConfiguration
    {
        public string? NodeId { get; init; }
    }
}
