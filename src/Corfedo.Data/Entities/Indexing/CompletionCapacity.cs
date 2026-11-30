using System.Text.Json.Serialization;

namespace Corfedo.Data.Entities.Indexing;

/// <summary>
/// How the storage that holds the artifact namespace is bounded: <see cref="Dedicated"/>, a volume whose enforced size the deployment
/// declares; <see cref="Shared"/>, a filesystem shared with other data, where the budget is the only limit and free space is checked
/// instead; <see cref="Unbounded"/>, storage without a physical limit, such as an object store, where the budget is the only limit.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ArtifactVolume>))]
public enum ArtifactVolume { Dedicated, Shared, Unbounded }

/// <summary>
/// Installation-wide admission for the artifact namespace: outstanding completions and one storage budget. The charge is
/// the sum of the attempts' storage charges plus bytes under the namespace that belong to no attempt.
/// </summary>
public sealed class CompletionCapacity
{
    public int Id { get; set; } = 1;
    public int MaximumOutstanding { get; set; } = 32;
    public int MaximumOutstandingPerTenant { get; set; } = 8;
    public long BudgetBytes { get; set; }
    public ArtifactVolume Volume { get; set; }
    // Space kept free beyond the budget; on a shared volume free space must cover the unused budget plus this headroom.
    public long HeadroomBytes { get; set; }
    public int Outstanding { get; set; }
    public long ChargeBytes { get; set; }
    public long UnattributedBytes { get; set; }
    public DateTimeOffset? ConfiguredAt { get; set; }
    // Admission opens once a sweep has measured the namespace after the current configuration.
    public DateTimeOffset? MeasuredAt { get; set; }
}
