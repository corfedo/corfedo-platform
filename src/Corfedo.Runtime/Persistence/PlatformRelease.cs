using System.Reflection;
using System.Text;
using Corfedo.Data.Entities.System;

namespace Corfedo.Runtime.Persistence;

/// <summary>
/// A platform release and the releases it runs beside in a rolling update. <see cref="Current"/> is this binary's, from the
/// <c>Version</c> and <c>CorfedoRunsBeside</c> build properties that the Runtime assembly carries as metadata.
/// </summary>
public sealed class PlatformRelease
{
    /// <summary>This binary's release.</summary>
    public static PlatformRelease Current { get; } = FromAssembly(typeof(PlatformRelease).Assembly);

    /// <summary>The release, such as <c>0.0.4</c>.</summary>
    public string Release { get; }

    /// <summary>The releases this release runs beside; it never contains <see cref="Release"/>.</summary>
    public IReadOnlyList<string> RunsBeside { get; }

    /// <summary>The releases allowed to start on a database this release migrated: itself, then the releases it runs beside.</summary>
    public IReadOnlyList<string> Starts => [Release, .. RunsBeside];

    /// <exception cref="ArgumentException">A release is empty, contains white space or a comma, or is longer than
    /// <see cref="SchemaRelease.MaxReleaseBytes"/>; the release runs beside itself; or the releases allowed to start exceed
    /// <see cref="SchemaRelease.MaxStarts"/> or <see cref="SchemaRelease.MaxStartsBytes"/>.</exception>
    public PlatformRelease(string release, IReadOnlyList<string> runsBeside)
    {
        if (!Valid(release))
            throw new ArgumentException($"A release must be a version of 1 to {SchemaRelease.MaxReleaseBytes} bytes without white space or commas.", nameof(release));
        if (!runsBeside.All(Valid))
            throw new ArgumentException($"A release this release runs beside must be a version of 1 to {SchemaRelease.MaxReleaseBytes} bytes without white "
                + "space or commas.", nameof(runsBeside));
        if (runsBeside.Contains(release, StringComparer.Ordinal))
            throw new ArgumentException($"Release {release} cannot run beside itself.", nameof(runsBeside));
        Release = release;
        RunsBeside = runsBeside.Distinct(StringComparer.Ordinal).ToArray();
        if (Starts.Count > SchemaRelease.MaxStarts || Encoding.UTF8.GetByteCount(string.Join(',', Starts)) > SchemaRelease.MaxStartsBytes)
            throw new ArgumentException($"Release {release} allows more than {SchemaRelease.MaxStarts} releases or {SchemaRelease.MaxStartsBytes} bytes of "
                + "releases to start.", nameof(runsBeside));
    }

    private static bool Valid(string release) => !string.IsNullOrEmpty(release) && !release.Any(x => char.IsWhiteSpace(x) || x == ',')
        && Encoding.UTF8.GetByteCount(release) <= SchemaRelease.MaxReleaseBytes;

    private static PlatformRelease FromAssembly(Assembly assembly)
    {
        var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        var release = metadata.GetValueOrDefault("CorfedoRelease") ?? throw new InvalidOperationException($"{assembly.GetName().Name} carries no release.");
        var runsBeside = (metadata.GetValueOrDefault("CorfedoRunsBeside") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new(release, runsBeside);
    }
}
