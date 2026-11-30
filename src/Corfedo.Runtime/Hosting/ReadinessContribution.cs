namespace Corfedo.Runtime.Hosting;

/// <summary>
/// One component's share of the process's readiness, read on each <c>/health/ready</c> request. Each composed component that reports
/// readiness registers its own contribution.
/// </summary>
public interface IReadinessContribution
{
    ValueTask<ReadinessResult> ReadAsync(CancellationToken cancellationToken);
}

/// <summary>
/// A contribution's current result. <see cref="Unready"/> makes the process unready; <see cref="Detail"/>, when <see cref="Name"/> is set, is
/// reported under that name: with the failures of an unready process, otherwise as information that leaves the process ready.
/// </summary>
public sealed record ReadinessResult
{
    public static readonly ReadinessResult Ready = new();

    public bool Unready { get; init; }
    public string? Name { get; init; }
    public object? Detail { get; init; }
}
