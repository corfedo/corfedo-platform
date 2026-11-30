namespace Corfedo.Runtime.Security;

/// <summary>A PEM certificate file the process loads from the path configured at <see cref="Key"/>, registered for expiry checks.</summary>
public sealed record CertificateFile
{
    /// <summary>Served by a listener.</summary>
    public const string Served = "served";
    /// <summary>Presented as a client identity.</summary>
    public const string Presented = "presented";
    /// <summary>Trusted as a CA.</summary>
    public const string Trusted = "trusted";

    /// <summary><see cref="Served"/>, <see cref="Presented"/> or <see cref="Trusted"/>.</summary>
    public required string Usage { get; init; }
    /// <summary>The configuration key whose value is the file's path; a file whose key has no value is not loaded.</summary>
    public required string Key { get; init; }
}
