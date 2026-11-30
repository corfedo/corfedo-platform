using Microsoft.Extensions.Caching.Memory;
using Corfedo.Intelligence.Dependencies.Lockfiles;

namespace Corfedo.Intelligence.Dependencies.Repositories;

/// <summary>
/// The lockfile graphs of builds, shared by the dependency tab's reads. A build's dependency evidence never changes, so a graph read for
/// one page or expanded row serves the build's later pages and expansions until it idles out or memory runs short; a new build has new
/// keys. Each read still checks the caller's access to the repository and its serving build before it asks for a graph.
/// </summary>
public sealed class DependencyGraphCache : IDisposable
{
    // An estimate of a graph's memory: its package rows with their strings, and its edges with their indexes.
    private const long PackageBytes = 400, EdgeBytes = 120;
    private readonly MemoryCache _graphs = new(new MemoryCacheOptions { SizeLimit = 256L * 1024 * 1024 });

    internal LockfileGraph? Get(Guid build, int file) => _graphs.Get<LockfileGraph>((build, file));

    internal void Add(Guid build, int file, LockfileGraph graph, int packages, int edges) =>
        _graphs.Set((build, file), graph, new MemoryCacheEntryOptions { Size = packages * PackageBytes + edges * EdgeBytes, SlidingExpiration = TimeSpan.FromMinutes(15) });

    public void Dispose() => _graphs.Dispose();
}
