namespace Corfedo.Channel.Api;

// One repository's packages at its serving build, one row per package version and kind of use. Query matches package names; Vulnerable
// keeps the uses with unresolved findings and needs security read. Limit counts rows.
public sealed record ListDependencies
{
    public required string Repository { get; init; }
    public string? Query { get; init; }
    public DependencyEcosystem? Ecosystem { get; init; }
    // An exact package name, with Ecosystem.
    public string? Package { get; init; }
    // An exact version or requirement text, with Package.
    public string? Version { get; init; }
    public DependencyDirectness? Directness { get; init; }
    public bool Vulnerable { get; init; }
    public string? Cursor { get; init; }
    public int Limit { get; init; } = 50;
}
