namespace Corfedo.Intelligence.Dependencies;

public sealed record UpdatePackageDirectory
{
    public required long RepositoryId { get; init; }
}

public sealed record ReconcilePackageDirectory;

public sealed record RebuildPackageDirectory;
