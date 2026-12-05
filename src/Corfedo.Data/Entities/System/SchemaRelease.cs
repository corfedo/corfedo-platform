namespace Corfedo.Data.Entities.System;

/// <summary>
/// The releases of the schema, a single row: the release whose <c>migrate</c> started last and the releases allowed to start on the
/// database. Only the deployment credential writes it; every process reads it before it starts.
/// </summary>
public sealed class SchemaRelease
{
    /// <summary>The most bytes of one release.</summary>
    public const int MaxReleaseBytes = 64;

    /// <summary>The most releases allowed to start.</summary>
    public const int MaxStarts = 32;

    /// <summary>The most bytes of the releases allowed to start, joined by commas.</summary>
    public const int MaxStartsBytes = 2048;

    public int Id { get; set; } = 1;
    public string Release { get; set; } = "";
    public string[] Starts { get; set; } = [];
}
