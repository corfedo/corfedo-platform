namespace Corfedo.Data.Entities.Fleet;

/// <summary>
/// When Control observed node heartbeats, shared by every Control instance. The health sweep sets <see cref="ObservedUntil"/>;
/// the latest interruption runs from <see cref="GapStartedAt"/> to <see cref="ObservingSince"/>.
/// </summary>
public sealed class FleetObservation
{
    public int Id { get; set; } = 1;
    public DateTimeOffset ObservedUntil { get; set; }
    public DateTimeOffset GapStartedAt { get; set; }
    public DateTimeOffset ObservingSince { get; set; }
}
