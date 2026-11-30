using Corfedo.Runtime.Persistence.Storage;

namespace Corfedo.Features.Indexing.Artifacts;

/// <summary>Bytes found under <c>attempts/</c>, grouped by attempt prefix; anything outside a prefix is listed by key.</summary>
public sealed record ArtifactNamespaceUsage
{
    public required IReadOnlyDictionary<string, long> Prefixes { get; init; }
    public required IReadOnlyDictionary<string, long> Outside { get; init; }
}

/// <summary>
/// Measures and deletes attempt output in shared storage. An attempt prefix is
/// <c>attempts/{tenant}/{repository}/{build}/{attempt}/{nonce}</c>. Only keys under <c>attempts/</c> belong to Control;
/// the rest of the namespace is neither measured nor deleted.
/// </summary>
public static class EngineArtifactNamespace
{
    public const string AttemptsRoot = "attempts";
    private const int PrefixSegments = 6;

    /// <summary>The attempt prefix of a key, or null for keys outside every prefix.</summary>
    public static string? PrefixOf(string key)
    {
        var parts = key.Split('/');
        return parts.Length > PrefixSegments && parts[0] == AttemptsRoot ? string.Join('/', parts[..PrefixSegments]) : null;
    }

    /// <summary>Total measured bytes, inside and outside attempt prefixes.</summary>
    public static long Total(ArtifactNamespaceUsage usage) =>
        usage.Prefixes.Values.Concat(usage.Outside.Values).Aggregate(0L, (sum, bytes) => checked(sum + bytes));

    public static async Task<ArtifactNamespaceUsage> MeasureAsync(IStorageDriver storage, CancellationToken ct)
    {
        var prefixes = new Dictionary<string, long>(StringComparer.Ordinal);
        var outside = new Dictionary<string, long>(StringComparer.Ordinal);
        await foreach (var item in storage.ListAsync(AttemptsRoot + "/", ct))
        {
            var map = PrefixOf(item.Key) is { } prefix ? prefixes : outside;
            var name = PrefixOf(item.Key) ?? item.Key;
            map[name] = checked(map.GetValueOrDefault(name) + item.SizeBytes);
        }
        return new() { Prefixes = prefixes, Outside = outside };
    }

    /// <summary>The bytes remaining under one attempt prefix or outside key; 0 when nothing exists.</summary>
    public static async Task<long> MeasureKeyAsync(IStorageDriver storage, string key, CancellationToken ct)
    {
        RequireKey(key);
        long bytes = 0;
        await foreach (var item in storage.ListAsync(key, ct))
            if (item.Key == key || item.Key.StartsWith(key + "/", StringComparison.Ordinal)) bytes = checked(bytes + item.SizeBytes);
        return bytes;
    }

    /// <summary>Deletes one attempt prefix or outside key. A missing key is already deleted.</summary>
    public static async Task DeleteAsync(IStorageDriver storage, string key, CancellationToken ct)
    {
        RequireKey(key);
        await storage.DeleteAsync([key], ct);
        await storage.DeletePrefixAsync(key, ct);
    }

    /// <summary>Checks that the namespace is on a dedicated volume no larger than its declared limit.</summary>
    public static void VerifyVolume(IStorageDriver storage, long limit, long requiredBytes)
    {
        // A directory on an unbounded shared filesystem is not evidence of a quota, even if an operator names a limit.
        if (storage.Volume() is not { } volume || limit <= 0 || volume.TotalBytes <= 0 || volume.TotalBytes > limit || requiredBytes < 0
            || requiredBytes > volume.TotalBytes)
            throw new InvalidOperationException("Storage requires an enforced finite dedicated volume within the configured physical limit.");
    }

    private static void RequireKey(string key)
    {
        if (!StorageKeys.Valid(key) || key != AttemptsRoot && !key.StartsWith(AttemptsRoot + "/", StringComparison.Ordinal))
            throw new ArgumentException("Invalid artifact namespace key.", nameof(key));
    }
}
