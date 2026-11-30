namespace Corfedo.Data.Entities.System;

/// <summary>
/// The installation's claim on its shared storage namespace, a single row: the storage identity that the namespace's
/// <c>.corfedo-root-id</c> marker holds and the target it was claimed for: the driver (<c>Disk</c> or <c>S3</c>), the S3 endpoint the
/// client uses (null on disk), the location (the disk root or the bucket) and the key prefix (empty on disk and without one). A claim
/// is pending from the first configuration until that configuration completes, then active (<see cref="ActivatedAt"/>). Only the
/// deployment credential writes it.
/// </summary>
public sealed class SharedStorageClaim
{
    public int Id { get; set; } = 1;
    public Guid Identity { get; set; }
    public string Driver { get; set; } = "";
    public string? Endpoint { get; set; }
    public string Location { get; set; } = "";
    public string Prefix { get; set; } = "";
    public DateTimeOffset ClaimedAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
}
