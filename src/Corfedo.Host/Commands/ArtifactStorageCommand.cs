using System.Text.Json;
using Corfedo.Features.Indexing.Storage;
using Corfedo.Runtime.Persistence.Storage;

namespace Corfedo.Host.Commands;

/// <summary>Configuration of <c>artifact-storage status</c>: the shared storage the command measures.</summary>
public sealed record ArtifactStorageStatusConfiguration
{
    public required StorageOptions Storage { get; init; }
}

/// <summary><c>artifact-storage configure|status</c>: the artifact namespace's storage limits.</summary>
public static class ArtifactStorageCommand
{
    public static async Task RunAsync(string configurationPath, CancellationToken ct)
    {
        var configuration = JsonSerializer.Deserialize<ArtifactStorageConfiguration>(await File.ReadAllTextAsync(configurationPath, ct))
            ?? throw new InvalidOperationException("Artifact storage configuration is required.");
        var changed = await OperatorCommand.InvokeAsync(ConfigureArtifactStorageHandler.Command, _ => { },
            new ConfigureArtifactStorage { Configuration = configuration }, ct);
        Console.WriteLine(changed
            ? "Artifact storage limits committed; indexing admission opens after the next storage sweep measures the namespace."
            : "Artifact storage limits are unchanged.");
    }

    /// <summary>Prints the configured limits with the root's measured bytes and free space as JSON; exits with status 1 before configuration.</summary>
    public static async Task<int> StatusAsync(string configurationPath, CancellationToken ct)
    {
        var configuration = JsonSerializer.Deserialize<ArtifactStorageStatusConfiguration>(await File.ReadAllTextAsync(configurationPath, ct))
            ?? throw new InvalidOperationException("Artifact storage status configuration is required.");
        if (await OperatorCommand.InvokeAsync("artifact-storage status", _ => { }, new ReadArtifactStorageStatus { Storage = configuration.Storage }, ct)
            is not { } space)
        {
            Console.Error.WriteLine("Artifact storage is not configured; run artifact-storage configure.");
            return 1;
        }

        Console.WriteLine(JsonSerializer.Serialize(space));
        return 0;
    }
}
