namespace Corfedo.Runtime.Persistence;

/// <summary>The connections a composed part of the process opens besides the product pool.</summary>
public sealed record DatabaseShare
{
    public DatabaseShare(string name, int connections)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfLessThan(connections, 1);
        (Name, Connections) = (name, connections);
    }

    /// <summary>The part's name: its pool's or its connection's Application Name.</summary>
    public string Name { get; }
    public int Connections { get; }
}
