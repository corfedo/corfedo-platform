using System.Security.Cryptography;
using System.Text.Json;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Runtime.Persistence.Storage;

namespace Corfedo.Features.Indexing.Artifacts;

/// <summary>
/// Reads accepted metadata artifacts in one forward pass from shared storage, at the keys the indexer wrote. Bytes that differ from
/// the reference's size or SHA-256 are a storage fault (<see cref="ArtifactIntegrityException"/>); a failure after that
/// check is the artifact itself (<see cref="ArtifactValidationException"/>). A missing object or unavailable storage is an
/// <see cref="IOException"/>.
/// </summary>
public sealed class EngineArtifactReader(IStorageDriver storage, EngineArtifactStorageOptions options)
{
    /// <summary>
    /// Reads one accepted metadata artifact of the expected kind and returns its JSON section. Reads share the caller's
    /// <paramref name="budget"/>, which cancels when storage makes no progress for 60 seconds. Malformed framing or JSON
    /// surfaces as the parser's exception (<see cref="JsonException"/>, <see cref="EndOfStreamException"/> and similar) for the
    /// caller to map to <see cref="ArtifactValidationException"/>.
    /// </summary>
    public async Task<JsonDocument> ReadAsync(ArtifactReference reference, ArtifactKind kind, ArtifactProgressBudget budget)
    {
        EngineArtifactFormat.Require(reference.Kind == kind && reference.Location is not null && reference.SizeBytes <= EngineArtifactFormat.MaximumMetadataArtifactBytes);
        var bytes = new byte[(int)reference.SizeBytes];
        if (reference.Location!.Backend != options.Backend) throw new IOException("The accepted artifact backend is not configured here.");
        await using (var source = await storage.OpenReadAsync(reference.Location.Key, budget.Token))
        {
            var stream = new ArtifactProgressStream(source, budget);
            var read = 0;
            while (read < bytes.Length)
            {
                var count = await stream.ReadAsync(bytes.AsMemory(read), budget.Token);
                if (count == 0) throw new ArtifactIntegrityException();
                read += count;
            }
            if (await stream.ReadAsync(new byte[1], budget.Token) != 0) throw new ArtifactIntegrityException();
        }
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), reference.Sha256.Span)) throw new ArtifactIntegrityException();
        return (await EngineArtifactFormat.ReadAsync(new MemoryStream(bytes, writable: false), reference, budget.Token))!;
    }
}
