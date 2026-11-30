using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Corfedo.Runtime.Persistence.Storage;

internal sealed class DiskEntryNotFoundException() : IOException("The storage entry was not found.");

/// <summary>Descriptor-relative opens that reject symbolic links at every path component, directory flushes and hard links.</summary>
internal static class DiskFiles
{
    // Linux O_DIRECTORY and O_NOFOLLOW differ by architecture: ARM64 uses 0x4000 and 0x8000, where 0x10000 is O_DIRECT.
    // The macOS values and O_NONBLOCK and O_CLOEXEC are the same on both architectures.
    private static int DirectoryFlag => OperatingSystem.IsMacOS() ? 0x100000 : LinuxFlags().Directory;
    private static int NoFollowFlag => OperatingSystem.IsMacOS() ? 0x100 : LinuxFlags().NoFollow;
    private static (int Directory, int NoFollow) LinuxFlags() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => (0x10000, 0x20000),
        Architecture.Arm64 => (0x4000, 0x8000),
        var other => throw new PlatformNotSupportedException($"Disk storage supports Linux x64 and ARM64, not {other}.")
    };
    private static int NonBlockFlag => OperatingSystem.IsMacOS() ? 0x4 : 0x800;
    private static int CloseOnExecFlag => OperatingSystem.IsMacOS() ? 0x1000000 : 0x80000;
    private const int NotFound = 2;
    private const int Exists = 17;

    public static SafeFileHandle OpenRelative(string root, string key)
    {
        var directory = Handle(open(root, DirectoryFlag | NoFollowFlag | CloseOnExecFlag));
        try
        {
            var parts = key.Split('/');
            for (var i = 0; i < parts.Length; i++)
            {
                var next = Handle(openat(directory, parts[i], NoFollowFlag | NonBlockFlag | CloseOnExecFlag | (i < parts.Length - 1 ? DirectoryFlag : 0)));
                directory.Dispose();
                directory = next;
            }

            return directory;
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }

    public static void SyncDirectory(string path)
    {
        using var handle = Handle(open(path, DirectoryFlag | NoFollowFlag | CloseOnExecFlag));
        if (fsync(handle) != 0) throw new IOException("Storage directory flush failed.");
    }

    /// <summary>Creates <paramref name="target"/> as a hard link to <paramref name="source"/>; false when the target exists.</summary>
    public static bool TryLink(string source, string target)
    {
        if (link(source, target) == 0) return true;
        var error = Marshal.GetLastPInvokeError();
        if (error == Exists) return false;
        throw new IOException($"Storage publish failed ({error}).");
    }

    /// <summary>Checks that the root's marker holds <paramref name="expected"/>; a root without one is unavailable, not empty.</summary>
    public static void VerifyRootIdentity(string root, Guid expected)
    {
        if (expected == Guid.Empty)
            throw new IOException("Shared storage is not configured; run artifact-storage configure.");
        var found = ReadMarker(root) ?? throw new IOException("Storage root identity is unavailable.");
        if (found != expected) throw StorageKeys.Mismatch(found, expected);
    }

    /// <summary>The identity the root's marker holds, or null when the root exists without one.</summary>
    public static Guid? ReadMarker(string root)
    {
        using var directory = Handle(open(root, DirectoryFlag | NoFollowFlag | CloseOnExecFlag), "The storage root does not exist.");
        SafeFileHandle handle;
        try
        {
            handle = Handle(openat(directory, StorageKeys.RootIdentityMarker, NoFollowFlag | NonBlockFlag | CloseOnExecFlag));
        }
        catch (DiskEntryNotFoundException)
        {
            return null;
        }

        using (handle)
        using (var file = new FileStream(handle, FileAccess.Read, 1))
        {
            Span<byte> value = stackalloc byte[37];
            var read = 0;
            while (read < value.Length && file.Read(value[read..]) is var count and > 0) read += count;
            return StorageKeys.ParseMarker(value[..read]);
        }
    }

    /// <summary>
    /// Creates the root's marker without replacing one: a staging file of this writer's own is created exclusively, written and flushed,
    /// hard-linked to the marker and the root flushed, also when an equal marker already exists. A different marker is a
    /// <see cref="StorageIdentityMismatchException"/>. The staging file is never reopened, so a marker that shares its inode is never
    /// truncated.
    /// </summary>
    public static void CreateMarker(string root, Guid identity)
    {
        var staging = Path.Combine(root, MarkerStagingPrefix + Guid.NewGuid().ToString("N"));
        try
        {
            using (var file = new FileStream(staging, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, BufferSize = 0 }))
            {
                file.Write(StorageKeys.Marker(identity));
                file.Flush(flushToDisk: true);
            }

            TryLink(staging, Path.Combine(root, StorageKeys.RootIdentityMarker));
        }
        finally
        {
            File.Delete(staging);
        }

        SyncDirectory(root);
        var found = ReadMarker(root) ?? throw new IOException("The storage marker was not created.");
        if (found != identity) throw StorageKeys.Mismatch(found, identity);
    }

    /// <summary>
    /// The name prefix of a marker staging file, which a stopped configuration can leave at the root; such a file is not an entry of the
    /// namespace.
    /// </summary>
    public const string MarkerStagingPrefix = ".corfedo-root-id.staging-";

    /// <summary>Whether <paramref name="name"/> at the root is the marker or a marker staging file.</summary>
    public static bool MarkerFile(string name) =>
        name == StorageKeys.RootIdentityMarker || name.StartsWith(MarkerStagingPrefix, StringComparison.Ordinal);

    /// <summary>
    /// The nearest directory above <paramref name="root"/> that holds a marker, or null. The ancestors are those of the root's real path,
    /// so a symbolic link cannot hide a marked directory that physically contains the root.
    /// </summary>
    public static string? EnclosingMarker(string root)
    {
        // Reaching the root needs search permission on every ancestor, which is all a marker's existence check needs.
        for (var directory = Path.GetDirectoryName(RealPath(root)); directory is not null; directory = Path.GetDirectoryName(directory))
        {
            var marker = new FileInfo(Path.Combine(directory, StorageKeys.RootIdentityMarker));
            if (marker.Exists || marker.LinkTarget is not null) return directory;
        }

        return null;
    }

    /// <summary>The path with every symbolic link resolved.</summary>
    public static string RealPath(string path)
    {
        var resolved = realpath(path, IntPtr.Zero);
        if (resolved == IntPtr.Zero)
            throw new IOException($"The storage root cannot be resolved ({Marshal.GetLastPInvokeError()}).");
        try
        {
            return Marshal.PtrToStringUTF8(resolved)!;
        }
        finally
        {
            free(resolved);
        }
    }

    private static SafeFileHandle Handle(int descriptor, string? notFound = null)
    {
        if (descriptor >= 0) return new SafeFileHandle((nint)descriptor, ownsHandle: true);
        var error = Marshal.GetLastPInvokeError();
        if (error == NotFound)
            throw notFound is null ? new DiskEntryNotFoundException() : new IOException(notFound);
        throw new IOException($"Storage access failed ({error}).");
    }

    [DllImport("libc", SetLastError = true)] private static extern int open(string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int openat(SafeFileHandle directory, string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int fsync(SafeFileHandle descriptor);
    [DllImport("libc", SetLastError = true)] private static extern int link(string source, string target);
    [DllImport("libc", SetLastError = true)] private static extern IntPtr realpath(string path, IntPtr resolved);
    [DllImport("libc")] private static extern void free(IntPtr pointer);
}
