using Corfedo.Features.Indexing.Artifacts;

namespace Corfedo.Features.Tests.Indexing.Artifacts;

[Trait("Category", "Unit")]
public sealed class EngineArtifactNamespaceTests
{
    private const string Prefix = "attempts/t/1/b/1/n1";

    [Fact]
    public async Task Measure_groups_bytes_by_attempt_prefix_and_lists_other_attempts_keys_by_key()
    {
        using var f = new EngineArtifactFixture();
        Write(f, Prefix + "/shard", 10); Write(f, Prefix + "/nested/manifest", 5); Write(f, Prefix + "/.corfedo-staging-x", 7);
        Write(f, "attempts/t/1/b/2/n2/shard", 3); Write(f, ".corfedo-staging-root", 4); Write(f, "lost+found/x", 1); Write(f, "attempts/t/stray", 2);
        var usage = await EngineArtifactNamespace.MeasureAsync(f.Driver, Ct);
        Assert.Equal(new Dictionary<string, long> { [Prefix] = 22, ["attempts/t/1/b/2/n2"] = 3 }, usage.Prefixes);
        Assert.Equal(new Dictionary<string, long> { ["attempts/t/stray"] = 2 }, usage.Outside);
    }

    [Fact]
    public async Task Delete_removes_one_prefix_and_measure_key_reports_what_remains()
    {
        using var f = new EngineArtifactFixture();
        Write(f, Prefix + "/shard", 10); Write(f, Prefix + "1/shard", 4); Write(f, "attempts/t/1/b/2/n2/shard", 3); Write(f, "attempts/t/stray", 2);
        Assert.Equal(10, await EngineArtifactNamespace.MeasureKeyAsync(f.Driver, Prefix, Ct));
        await EngineArtifactNamespace.DeleteAsync(f.Driver, Prefix, Ct);
        await EngineArtifactNamespace.DeleteAsync(f.Driver, Prefix, Ct);
        Assert.False(Directory.Exists(Path.Combine(f.Root, Prefix)));
        Assert.Equal(0, await EngineArtifactNamespace.MeasureKeyAsync(f.Driver, Prefix, Ct));
        Assert.Equal(4, await EngineArtifactNamespace.MeasureKeyAsync(f.Driver, Prefix + "1", Ct));
        Assert.Equal(3, await EngineArtifactNamespace.MeasureKeyAsync(f.Driver, "attempts/t/1/b/2/n2", Ct));
        Assert.Equal(2, await EngineArtifactNamespace.MeasureKeyAsync(f.Driver, "attempts/t/stray", Ct));
        await EngineArtifactNamespace.DeleteAsync(f.Driver, "attempts/t/stray", Ct);
        Assert.Equal(0, await EngineArtifactNamespace.MeasureKeyAsync(f.Driver, "attempts/t/stray", Ct));
    }

    [Fact]
    public async Task Links_are_deleted_without_following_them_and_never_traversed()
    {
        using var f = new EngineArtifactFixture();
        using var outside = new EngineArtifactFixture();
        Write(outside, "kept", 6);
        Write(f, Prefix + "/shard", 1);
        File.CreateSymbolicLink(Path.Combine(f.Root, Prefix, "link"), Path.Combine(outside.Root, "kept"));
        Directory.CreateSymbolicLink(Path.Combine(f.Root, "attempts/t/1/b/9"), outside.Root);
        var usage = await EngineArtifactNamespace.MeasureAsync(f.Driver, Ct);
        Assert.Equal(1, usage.Prefixes[Prefix]); Assert.Equal(0, usage.Outside["attempts/t/1/b/9"]);
        await EngineArtifactNamespace.DeleteAsync(f.Driver, Prefix, Ct);
        await Assert.ThrowsAsync<IOException>(() => EngineArtifactNamespace.DeleteAsync(f.Driver, "attempts/t/1/b/9/n/x", Ct));
        await EngineArtifactNamespace.DeleteAsync(f.Driver, "attempts/t/1/b/9", Ct);
        Assert.False(Path.Exists(Path.Combine(f.Root, "attempts/t/1/b/9")));
        Assert.True(File.Exists(Path.Combine(outside.Root, "kept")));
    }

    [Fact]
    public async Task Every_operation_requires_the_root_identity_and_valid_keys()
    {
        using var f = new EngineArtifactFixture();
        Write(f, Prefix + "/shard", 1);
        await Assert.ThrowsAsync<ArgumentException>(() => EngineArtifactNamespace.DeleteAsync(f.Driver, ".corfedo-root-id", Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => EngineArtifactNamespace.DeleteAsync(f.Driver, "lost+found", Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => EngineArtifactNamespace.DeleteAsync(f.Driver, "attempts/../x", Ct));
        File.WriteAllText(Path.Combine(f.Root, ".corfedo-root-id"), Guid.NewGuid().ToString("D"));
        await Assert.ThrowsAnyAsync<IOException>(() => EngineArtifactNamespace.DeleteAsync(f.Driver, Prefix, Ct));
        await Assert.ThrowsAnyAsync<IOException>(() => EngineArtifactNamespace.MeasureAsync(f.Driver, Ct));
        Assert.True(File.Exists(Path.Combine(f.Root, Prefix, "shard")));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Write(EngineArtifactFixture f, string key, int bytes)
    {
        var path = Path.Combine(f.Root, key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllBytes(path, new byte[bytes]);
    }
}
