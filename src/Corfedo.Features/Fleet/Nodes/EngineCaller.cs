using Corfedo.Data.Entities.Fleet;

namespace Corfedo.Features.Fleet.Nodes;

/// <summary>
/// The engine node an engine call comes from, as its client certificate names it at the engine listener. Handlers check it against the node
/// row under the node lock (<see cref="EngineNodeFences"/>).
/// </summary>
public sealed record EngineCaller
{
    public required string NodeId { get; init; }
    public required EngineNodeRole Role { get; init; }
    public required DateTimeOffset NotBefore { get; init; }
    public required DateTimeOffset NotAfter { get; init; }
}
