using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Authorization;

public enum ResourceSelectionMode { All, Only }

[MessagePackObject]
public sealed record ResourceKindSelection
{
    public const int MaximumResources = 10_000;
    private IReadOnlyList<long> _ids = Array.AsReadOnly(Array.Empty<long>());

    [Key(0)] public required ResourceSelectionMode Mode { get; init; }
    [Key(1)] public required IReadOnlyList<long> Ids
    {
        get => _ids;
        init
        {
            if (value is null || value.Count > MaximumResources || value.Any(id => id <= 0))
                throw Invalid();
            _ids = Array.AsReadOnly(value.Distinct().Order().ToArray());
        }
    }

    public static ResourceKindSelection All { get; } = new() { Mode = ResourceSelectionMode.All, Ids = [] };

    public void Validate()
    {
        if (!Enum.IsDefined(Mode) || (Mode == ResourceSelectionMode.All && Ids.Count != 0))
            throw Invalid();
    }

    public bool Equals(ResourceKindSelection? other) => other is not null && Mode == other.Mode && Ids.SequenceEqual(other.Ids);
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Mode);
        foreach (var id in Ids) hash.Add(id);
        return hash.ToHashCode();
    }

    public bool Contains(long id) => id > 0 && (Mode == ResourceSelectionMode.All || (Mode == ResourceSelectionMode.Only && Ids.Contains(id)));

    private static OperationFailure Invalid() => new(FailureCode.Unauthenticated, "Invalid resource selection.");
}

[MessagePackObject]
public sealed record ResourceSelection
{
    [Key(0)] public required ResourceKindSelection Repositories { get; init; }

    public static ResourceSelection All { get; } = new() { Repositories = ResourceKindSelection.All };

    public void Validate()
    {
        if (Repositories is null)
            throw new OperationFailure(FailureCode.Unauthenticated, "Every resource kind requires a selection.");
        Repositories.Validate();
    }
}
