using System.Security.Cryptography;
using Corfedo.Runtime.Persistence.Storage;

namespace Corfedo.Runtime.Tests.Persistence.Storage;

[Trait("Category", "Unit")]
public sealed class DiskStorageDriverTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("corfedo-storage-").FullName;
    private readonly string _outside = Directory.CreateTempSubdirectory("corfedo-storage-outside-").FullName;
    private readonly DiskStorageDriver _driver;

    public DiskStorageDriverTests()
    {
        var identity = Guid.NewGuid();
        File.WriteAllText(Path.Combine(_root, StorageKeys.RootIdentityMarker), identity.ToString("D"));
        _driver = new(new() { Disk = new() { Root = _root } }, identity);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        Directory.Delete(_outside, recursive: true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Put_is_create_only_and_accepts_the_same_bytes_again()
    {
        await PutAsync("content/t/ab/one", "first"u8.ToArray());
        await PutAsync("content/t/ab/one", "first"u8.ToArray());
        await Assert.ThrowsAsync<StorageConflictException>(() => PutAsync("content/t/ab/one", "other"u8.ToArray()));
        Assert.Equal("first"u8.ToArray(), await ReadAsync("content/t/ab/one"));
        Assert.Equal(new StoredObject { Key = "content/t/ab/one", SizeBytes = 5 }, await _driver.HeadAsync("content/t/ab/one", Ct));
        // Staging files are removed after every put.
        Assert.Equal(["one"], Directory.GetFiles(Path.Combine(_root, "content/t/ab")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Put_refuses_bytes_that_differ_from_their_hash_and_leaves_nothing()
    {
        await Assert.ThrowsAsync<StorageIntegrityException>(() =>
            _driver.PutAsync("content/t/ab/one", new MemoryStream("bytes"u8.ToArray()), SHA256.HashData("other"u8), Ct));
        Assert.Null(await _driver.HeadAsync("content/t/ab/one", Ct));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "content/t/ab")));
    }

    [Fact]
    public async Task Missing_keys_are_absent_only_while_the_root_identity_matches()
    {
        Assert.Null(await _driver.HeadAsync("attempts/missing", Ct));
        await Assert.ThrowsAsync<StorageKeyNotFoundException>(() => _driver.OpenReadAsync("attempts/missing", Ct));
        File.WriteAllText(Path.Combine(_root, StorageKeys.RootIdentityMarker), Guid.NewGuid().ToString("D"));
        await Assert.ThrowsAsync<StorageIdentityMismatchException>(() => _driver.HeadAsync("attempts/missing", Ct));
        await Assert.ThrowsAnyAsync<IOException>(() => PutAsync("attempts/new", [1]));
        await Assert.ThrowsAnyAsync<IOException>(async () => await _driver.ListAsync("", Ct).ToArrayAsync(Ct));
        await Assert.ThrowsAnyAsync<IOException>(() => _driver.DeletePrefixAsync("attempts", Ct));
    }

    [Fact]
    public async Task Listing_matches_keys_by_prefix_and_reports_links_without_following_them()
    {
        await PutAsync("attempts/a/one", new byte[3]);
        await PutAsync("attempts/a/nested/two", new byte[4]);
        await PutAsync("attempts/ab/three", new byte[5]);
        await PutAsync("content/four", new byte[6]);
        File.WriteAllBytes(Path.Combine(_outside, "kept"), new byte[7]);
        File.CreateSymbolicLink(Path.Combine(_root, "attempts/a/link"), Path.Combine(_outside, "kept"));
        Directory.CreateSymbolicLink(Path.Combine(_root, "attempts/linked"), _outside);

        Assert.Equal([("attempts/a/link", 0L), ("attempts/a/nested/two", 4L), ("attempts/a/one", 3L)], (await ListAsync("attempts/a/")).Select(x => (x.Key, x.SizeBytes)));
        Assert.Equal(["attempts/a/link", "attempts/a/nested/two", "attempts/a/one", "attempts/ab/three"], (await ListAsync("attempts/a")).Select(x => x.Key));
        Assert.Equal(["attempts/a/link", "attempts/a/nested/two", "attempts/a/one", "attempts/ab/three", "attempts/linked", "content/four"],
            (await ListAsync("")).Select(x => x.Key));
        Assert.Empty(await ListAsync("attempts/linked/"));
        Assert.Empty(await ListAsync("missing/"));
        Assert.Throws<ArgumentException>(() => _driver.ListAsync("../", Ct));
    }

    [Fact]
    public async Task Reads_and_deletes_never_pass_through_links()
    {
        File.WriteAllBytes(Path.Combine(_outside, "kept"), new byte[7]);
        Directory.CreateDirectory(Path.Combine(_root, "attempts"));
        File.CreateSymbolicLink(Path.Combine(_root, "attempts/link"), Path.Combine(_outside, "kept"));
        Directory.CreateSymbolicLink(Path.Combine(_root, "attempts/linked"), _outside);

        await Assert.ThrowsAnyAsync<IOException>(() => _driver.OpenReadAsync("attempts/link", Ct));
        await Assert.ThrowsAnyAsync<IOException>(() => _driver.OpenReadAsync("attempts/linked/kept", Ct));
        await Assert.ThrowsAnyAsync<IOException>(() => _driver.DeleteAsync(["attempts/linked/kept"], Ct));
        await Assert.ThrowsAnyAsync<IOException>(() => _driver.DeletePrefixAsync("attempts/linked/x", Ct));
        await Assert.ThrowsAnyAsync<IOException>(() => PutAsync("attempts/linked/new", [1]));
        // A prefix that is a link is not a directory of the namespace; the link itself is an entry.
        await _driver.DeletePrefixAsync("attempts/linked", Ct);
        await _driver.DeleteAsync(["attempts/link", "attempts/linked"], Ct);
        Assert.Equal(7, new FileInfo(Path.Combine(_outside, "kept")).Length);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_root, "attempts")));
    }

    [Fact]
    public async Task Delete_removes_entries_and_prefix_delete_removes_the_prefix_directory()
    {
        await PutAsync("attempts/p/one", [1]);
        await PutAsync("attempts/p/nested/two", [2]);
        await PutAsync("attempts/q/three", [3]);

        await _driver.DeleteAsync(["attempts/q/three", "attempts/q/missing", "attempts/p"], Ct);
        Assert.Equal(["attempts/p/nested/two", "attempts/p/one"], (await ListAsync("attempts/")).Select(x => x.Key));
        await _driver.DeletePrefixAsync("attempts/p", Ct);
        await _driver.DeletePrefixAsync("attempts/p", Ct);
        Assert.False(Directory.Exists(Path.Combine(_root, "attempts/p")));
        Assert.Empty(await ListAsync(""));
        Assert.True(File.Exists(Path.Combine(_root, StorageKeys.RootIdentityMarker)));
    }

    [Theory]
    [InlineData(".corfedo-root-id")]
    [InlineData("a/../b")]
    [InlineData("a//b")]
    [InlineData("/a")]
    [InlineData("a/")]
    [InlineData("a\\b")]
    public async Task Invalid_keys_are_refused(string key)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _driver.HeadAsync(key, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => PutAsync(key, [1]));
        await Assert.ThrowsAsync<ArgumentException>(() => _driver.DeleteAsync([key], Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => _driver.DeletePrefixAsync(key, Ct));
    }

    private Task PutAsync(string key, byte[] bytes) => _driver.PutAsync(key, new MemoryStream(bytes), SHA256.HashData(bytes), Ct);

    private async Task<byte[]> ReadAsync(string key)
    {
        await using var stream = await _driver.OpenReadAsync(key, Ct);
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes, Ct);
        return bytes.ToArray();
    }

    private async Task<StoredObject[]> ListAsync(string prefix) =>
        (await _driver.ListAsync(prefix, Ct).ToArrayAsync(Ct)).OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
}
