using System.Text.Json;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Indexing.Artifacts;

namespace Corfedo.Intelligence.Dependencies.Projection;

/// <summary>Reads the dependency evidence of an accepted build through the <see cref="EngineArtifactReader"/>.</summary>
internal static class DependencyArtifacts
{
    /// <summary>
    /// The dependency evidence of an accepted build, read from its manifest and <c>Dependencies</c> artifact. A build with
    /// dependencies disabled has no evidence. An unknown schema version throws <see cref="UnsupportedDependencySchemaException"/>.
    /// </summary>
    public static async Task<EngineDependencies> ReadAsync(EngineArtifactReader reader, ArtifactReference manifestReference,
        ArtifactReference? dependenciesReference, CancellationToken cancellationToken)
    {
        using var budget = new ArtifactProgressBudget(cancellationToken);
        try
        {
            BuildManifest manifest;
            using (var document = await reader.ReadAsync(manifestReference, ArtifactKind.BuildManifest, budget))
                manifest = EngineArtifactFormat.Manifest(document.RootElement);
            var listed = manifest.Artifacts.Where(x => x.Kind == ArtifactKind.Dependencies).ToArray();
            if (manifest.Dependencies == DatasetStatus.Disabled)
            {
                EngineArtifactFormat.Require(listed.Length == 0 && dependenciesReference is null);
                return new();
            }
            EngineArtifactFormat.Require(listed.Length == 1 && dependenciesReference is not null && listed[0].ArtifactId.Equals(dependenciesReference.ArtifactId)
                && listed[0].Sha256.Equals(dependenciesReference.Sha256) && listed[0].SizeBytes == dependenciesReference.SizeBytes);
            using var payload = await reader.ReadAsync(dependenciesReference!, ArtifactKind.Dependencies, budget);
            var dependencies = EngineDependencyPayload.Decode(payload.RootElement);
            EngineArtifactFormat.Require((manifest.Dependencies == DatasetStatus.Empty) == (dependencies.Files.Count == 0));
            return dependencies;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException("Artifact storage made no progress for 60 seconds.");
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException
            or FormatException or OverflowException or ArgumentException or EndOfStreamException)
        {
            throw new ArtifactValidationException();
        }
    }
}
