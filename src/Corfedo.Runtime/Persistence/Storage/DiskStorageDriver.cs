using System.Security.Cryptography;
using System.Text;

namespace Corfedo.Runtime.Persistence.Storage;

/// <summary>
/// The namespace as a directory (<see cref="DiskNamespace"/>), shared by every process on the host. <c>artifact-storage configure</c>
/// writes the identity marker before the first use. Every operation verifies it first and never follows a symbolic link below the root: reads open each path component without following links,
/// and other operations refuse paths that pass through a link or a file. A link is listed and deleted as an entry of its own.
/// A put writes a staging file in the key's own directory, flushes it, hard-links it to the key, which fails if the key exists, and
/// flushes the directories up to the root.
/// </summary>
public sealed class DiskStorageDriver : IStorageDriver, IStorageNamespace
{
    // A fresh ext4 or XFS volume holds lost+found at its root; it belongs to the filesystem, not to the namespace.
    private const string FilesystemDirectory = "lost+found";
    private const string StagingPrefix = ".corfedo-staging-";
    private const int MaximumDepth = 64;
    private readonly string _root;
    private readonly Guid _identity;

    public DiskStorageDriver(StorageOptions options, Guid identity)
    {
        options.Validate();
        if (options.Driver != StorageDriver.Disk)
            throw new ArgumentException("The disk driver requires Disk storage settings.", nameof(options));
        _root = Path.TrimEndingDirectorySeparator(options.Disk.Root);
        _identity = identity;
    }

    public Task VerifyAsync(CancellationToken cancellationToken)
    {
        Verify();
        return Task.CompletedTask;
    }

    Task<Guid?> IStorageNamespace.ReadMarkerAsync(CancellationToken cancellationToken) => Task.FromResult(DiskFiles.ReadMarker(_root));

    Task<bool> IStorageNamespace.EmptyAsync(Guid? claim, CancellationToken cancellationToken)
    {
        var empty = !new DirectoryInfo(_root).EnumerateFileSystemInfos().Any(item => !DiskFiles.MarkerFile(item.Name)
            && !(item.Name == FilesystemDirectory && item is DirectoryInfo { LinkTarget: null }));
        return Task.FromResult(empty);
    }

    Task<string?> IStorageNamespace.EnclosingMarkerAsync(CancellationToken cancellationToken) => Task.FromResult(DiskFiles.EnclosingMarker(_root));

    Task IStorageNamespace.PrepareAsync(Guid claim, CancellationToken cancellationToken) => Task.CompletedTask;

    Task IStorageNamespace.SyncMarkerAsync(CancellationToken cancellationToken)
    {
        DiskFiles.SyncDirectory(_root);
        return Task.CompletedTask;
    }

    Task IStorageNamespace.CreateMarkerAsync(Guid identity, CancellationToken cancellationToken)
    {
        DiskFiles.CreateMarker(_root, identity);
        return Task.CompletedTask;
    }

    StorageVolume? IStorageDriver.Volume() => Volume();

    public void Dispose() { }

    public async Task PutAsync(string key, Stream content, ReadOnlyMemory<byte> sha256, CancellationToken cancellationToken)
    {
        RequireKey(key);
        if (sha256.Length != SHA256.HashSizeInBytes)
            throw new ArgumentException("A put requires a SHA-256.", nameof(sha256));
        Verify();
        var parts = key.Split('/');
        var directory = CreateDirectories(parts[..^1]);
        var staging = Path.Combine(directory, StagingPrefix + Guid.NewGuid().ToString("N"));
        try
        {
            long size = 0;
            await using (var file = new FileStream(staging, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, BufferSize = 0 }))
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                int read;
                while ((read = await content.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    size += read;
                }

                if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), sha256.Span))
                    throw new StorageIntegrityException();
                file.Flush(flushToDisk: true);
            }

            if (!DiskFiles.TryLink(staging, Path.Combine(directory, parts[^1])) && !await HoldsAsync(key, size, sha256, cancellationToken))
                throw new StorageConflictException();
        }
        finally
        {
            File.Delete(staging);
        }

        for (var path = directory; ; path = Path.GetDirectoryName(path)!)
        {
            DiskFiles.SyncDirectory(path);
            if (path == _root) break;
        }
    }

    public Task<StoredObject?> HeadAsync(string key, CancellationToken cancellationToken)
    {
        RequireKey(key);
        Verify();
        try
        {
            using var handle = DiskFiles.OpenRelative(_root, key);
            using var file = new FileStream(handle, FileAccess.Read, 1);
            return Task.FromResult<StoredObject?>(new() { Key = key, SizeBytes = file.Length });
        }
        catch (DiskEntryNotFoundException)
        {
            // The root must be reachable now; a mount's empty backing directory is not positive absence.
            Verify();
            return Task.FromResult<StoredObject?>(null);
        }
    }

    public Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken)
    {
        RequireKey(key);
        Verify();
        try
        {
            return Task.FromResult<Stream>(new FileStream(DiskFiles.OpenRelative(_root, key), FileAccess.Read, 65536));
        }
        catch (DiskEntryNotFoundException)
        {
            Verify();
            throw new StorageKeyNotFoundException();
        }
    }

    public IAsyncEnumerable<StoredObject> ListAsync(string prefix, CancellationToken cancellationToken)
    {
        if (!StorageKeys.ValidPrefix(prefix))
            throw new ArgumentException("Invalid storage prefix.", nameof(prefix));
        return List(prefix, cancellationToken).ToAsyncEnumerable();
    }

    public Task DeleteAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken)
    {
        foreach (var key in keys) RequireKey(key);
        Verify();
        foreach (var key in keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A directory is not an entry; its contents are deleted by prefix.
            if (Resolve(key) is { } path && Item(path) is { } item && item is not DirectoryInfo { LinkTarget: null })
                item.Delete();
        }

        return Task.CompletedTask;
    }

    public Task DeletePrefixAsync(string prefix, CancellationToken cancellationToken)
    {
        RequireKey(prefix);
        Verify();
        // Directory.Delete removes links it meets without following them.
        if (Resolve(prefix) is { } path && Item(path) is DirectoryInfo { LinkTarget: null } directory)
            directory.Delete(recursive: true);
        return Task.CompletedTask;
    }

    /// <summary>The filesystem that holds the root: the innermost mounted filesystem that contains it.</summary>
    public StorageVolume Volume()
    {
        Verify();
        var drive = DriveInfo.GetDrives().Where(x => x.IsReady && IsWithin(x.RootDirectory.FullName, _root))
            .OrderByDescending(x => x.RootDirectory.FullName.Length).FirstOrDefault()
            ?? throw new IOException("The storage volume cannot be identified.");
        return new() { TotalBytes = drive.TotalSize, AvailableBytes = drive.AvailableFreeSpace };
    }

    private void Verify() => DiskFiles.VerifyRootIdentity(_root, _identity);

    private static void RequireKey(string key)
    {
        if (!StorageKeys.Valid(key)) throw new ArgumentException("Invalid storage key.", nameof(key));
    }

    private IEnumerable<StoredObject> List(string prefix, CancellationToken cancellationToken)
    {
        Verify();
        var cut = prefix.LastIndexOf('/');
        var directoryKey = cut < 0 ? "" : prefix[..cut];
        // Nothing is stored below a missing directory, a link or a file.
        var directory = directoryKey.Length == 0 ? _root : Directories(directoryKey);
        if (directory is not null)
            foreach (var entry in Walk(directory, directoryKey, prefix[(cut + 1)..], cancellationToken))
                yield return entry;
        Verify();
    }

    private IEnumerable<StoredObject> Walk(string directory, string directoryKey, string name, CancellationToken cancellationToken)
    {
        if (directoryKey.Count(c => c == '/') >= MaximumDepth)
            throw new IOException($"Storage nesting exceeds {MaximumDepth} levels.");
        FileSystemInfo[] items;
        try
        {
            items = new DirectoryInfo(directory).EnumerateFileSystemInfos().ToArray();
        }
        catch (DirectoryNotFoundException)
        {
            yield break;
        }

        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!item.Name.StartsWith(name, StringComparison.Ordinal)
                || (directoryKey.Length == 0 && DiskFiles.MarkerFile(item.Name))) continue;
            var key = directoryKey.Length == 0 ? item.Name : directoryKey + "/" + item.Name;
            if (Encoding.UTF8.GetByteCount(key) > 4096)
                throw new IOException("Storage key exceeds the supported bound.");
            if (item.LinkTarget is not null)
            {
                yield return new() { Key = key, SizeBytes = 0 };
                continue;
            }

            if (item is DirectoryInfo child)
            {
                foreach (var entry in Walk(child.FullName, key, "", cancellationToken)) yield return entry;
                continue;
            }

            long length;
            try
            {
                length = ((FileInfo)item).Length;
            }
            catch (FileNotFoundException)
            {
                continue;
            }

            yield return new() { Key = key, SizeBytes = length };
        }
    }

    // The directory of a key whose every component is a real directory; null when one is missing, a link or a file.
    private string? Directories(string key)
    {
        var path = _root;
        foreach (var part in key.Split('/'))
        {
            path = Path.Combine(path, part);
            if (Item(path) is not DirectoryInfo { LinkTarget: null }) return null;
        }

        return path;
    }

    private string CreateDirectories(IEnumerable<string> parts)
    {
        var path = _root;
        foreach (var part in parts)
        {
            path = Path.Combine(path, part);
            if (Item(path) is null) Directory.CreateDirectory(path);
            if (Item(path) is not DirectoryInfo { LinkTarget: null })
                throw new IOException("Storage paths cannot pass through links or files.");
        }

        return path;
    }

    // Every ancestor below the root must be a real directory; the key itself may be anything.
    private string? Resolve(string key)
    {
        var parts = key.Split('/');
        var path = _root;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            path = Path.Combine(path, parts[i]);
            var item = Item(path);
            if (item is null) return null;
            if (item is not DirectoryInfo || item.LinkTarget is not null)
                throw new IOException("Storage paths cannot pass through links or files.");
        }

        return Path.Combine(path, parts[^1]);
    }

    private static FileSystemInfo? Item(string path)
    {
        var directory = new DirectoryInfo(path);
        if (directory.Exists && directory.LinkTarget is null) return directory;
        var file = new FileInfo(path);
        return file.Exists || file.LinkTarget is not null ? file : directory.LinkTarget is not null ? directory : null;
    }

    private async Task<bool> HoldsAsync(string key, long size, ReadOnlyMemory<byte> sha256, CancellationToken cancellationToken)
    {
        await using var file = new FileStream(DiskFiles.OpenRelative(_root, key), FileAccess.Read, 65536);
        return file.Length == size && CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(file, cancellationToken), sha256.Span);
    }

    // The filesystem root keeps its trailing separator after trimming.
    private static bool IsWithin(string root, string path) =>
        WithSeparator(Path.GetFullPath(path)).StartsWith(WithSeparator(Path.GetFullPath(root)), StringComparison.Ordinal);

    private static string WithSeparator(string path) => Path.EndsInDirectorySeparator(path = Path.TrimEndingDirectorySeparator(path)) ? path : path + Path.DirectorySeparatorChar;
}
