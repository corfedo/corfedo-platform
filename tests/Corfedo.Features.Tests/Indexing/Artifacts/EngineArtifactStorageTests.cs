using System.Buffers.Binary;
using System.Security.Cryptography;
using Corfedo.Runtime.Persistence.Storage;
using Corfedo.Testing.Containers;
using Corfedo.Engine.Protocol.V1;
using Google.Protobuf;
using Corfedo.Features.Engine;
using Corfedo.Features.Indexing.Artifacts;

namespace Corfedo.Features.Tests.Indexing.Artifacts;

[Trait("Category", "Unit")]
public sealed class EngineArtifactStorageTests
{
    // Every manifest/member position: a missing file is positive absence with its hash, a size change is invalid, and the
    // restored file is accepted in place.
    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    public async Task Each_manifest_shard_and_dataset_detects_loss_and_size_change(int index)
    {
        using var files = new EngineArtifactFixture();
        var members = files.Shards().Concat([files.Write(ArtifactKind.Dependencies), files.Credentials()]).ToArray();
        var manifest = files.Manifest(members, datasets: true); var all = new[] { manifest }.Concat(members).ToArray();
        var reference = all[index]; var path = files.Source(reference); var original = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
        File.Delete(path);
        var missing = await Assert.ThrowsAsync<MissingEngineArtifactException>(() => files.ValidateAsync(manifest, datasets: true, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(reference.Sha256.ToByteArray(), missing.ArtifactHash);
        await File.WriteAllTextAsync(path, "different length", TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<ArtifactValidationException>(() => files.ValidateAsync(manifest, datasets: true, cancellationToken: TestContext.Current.CancellationToken));
        await File.WriteAllBytesAsync(path, original, TestContext.Current.CancellationToken);
        var accepted = await files.ValidateAsync(manifest, datasets: true, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(members, accepted.Artifacts);
    }

    [Fact]
    public async Task Accepts_in_place_with_references_at_the_indexer_keys_and_no_copies()
    {
        using var f = new EngineArtifactFixture();
        var artifacts = f.Shards().Concat([f.Write(ArtifactKind.Dependencies), f.Credentials()]).ToArray();
        var manifest = f.Manifest(artifacts, datasets: true);
        var before = Directory.GetFiles(f.Root, "*", SearchOption.AllDirectories).Order().ToArray();
        var result = await f.ValidateAsync(manifest, datasets: true, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(manifest, result.ManifestReference); Assert.Equal(artifacts, result.Artifacts);
        Assert.Equal(f.CommittedAt, result.Manifest.CommittedAt.ToDateTimeOffset());
        Assert.Equal(before, Directory.GetFiles(f.Root, "*", SearchOption.AllDirectories).Order().ToArray());
    }

    [Fact]
    public async Task Reads_the_diagnostic_counts_per_code()
    {
        using var f = new EngineArtifactFixture();
        var manifest = f.Manifest(f.Shards(), mutate: body => body["diagnostic_counts"] = Counts(("binary-policy", 70_000), ("file-omitted", 1)));
        var result = await f.ValidateAsync(manifest, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal([new DiagnosticCount { Code = "binary-policy", Count = 70_000 }, new DiagnosticCount { Code = "file-omitted", Count = 1 }],
            result.Manifest.DiagnosticCounts);
    }

    private static System.Text.Json.Nodes.JsonArray Counts(params (string Code, ulong Count)[] counts) =>
        new(counts.Select(x => (System.Text.Json.Nodes.JsonNode?)new System.Text.Json.Nodes.JsonObject { ["code"] = x.Code, ["count"] = x.Count }).ToArray());

    // Contents of members other than the manifest are verified by search nodes when they load the build.
    [Fact]
    public async Task Member_contents_are_not_read_during_acceptance()
    {
        using var f = new EngineArtifactFixture(); var shards = f.Shards(); var manifest = f.Manifest(shards);
        var bytes = await File.ReadAllBytesAsync(f.Source(shards[0]), TestContext.Current.CancellationToken);
        Array.Clear(bytes); await File.WriteAllBytesAsync(f.Source(shards[0]), bytes, TestContext.Current.CancellationToken);
        Assert.Equal(3, (await f.ValidateAsync(manifest, cancellationToken: TestContext.Current.CancellationToken)).Artifacts.Count);
    }

    // On a store that records checksums, a member whose stored SHA-256 differs from its reference is refused at acceptance, even
    // when its size matches; the disk driver records none and leaves contents to the search nodes.
    [Fact]
    [Trait("Category", "Integration")]
    public async Task On_S3_acceptance_compares_each_member_with_its_stored_SHA_256()
    {
        var ct = TestContext.Current.CancellationToken;
        using var f = new EngineArtifactFixture();
        var shards = f.Shards(); var manifest = f.Manifest(shards);
        var server = await S3TestServer.GetAsync();
        var options = await server.CreateBucketAsync(prefix: "installation");
        await server.MarkAsync(options, f.StorageIdentity);
        using var driver = S3StorageDriver.Create(options, f.StorageIdentity);
        await f.CopyToAsync(driver, ct);
        var storage = new EngineArtifactStorage(f.Options, driver);
        // Two shards and the credentials artifact.
        Assert.Equal(3, (await storage.ValidateAsync(manifest, f.Content, "shared", f.Prefix, false, ct)).Artifacts.Count);

        var replaced = new byte[shards[0].SizeBytes];
        await driver.DeleteAsync([shards[0].Location.Key], ct);
        await driver.PutAsync(shards[0].Location.Key, new MemoryStream(replaced), SHA256.HashData(replaced), ct);
        await Assert.ThrowsAsync<ArtifactValidationException>(() => storage.ValidateAsync(manifest, f.Content, "shared", f.Prefix, false, ct));
        await driver.DeleteAsync([shards[0].Location.Key], ct);
        var missing = await Assert.ThrowsAsync<MissingEngineArtifactException>(() => storage.ValidateAsync(manifest, f.Content, "shared", f.Prefix, false, ct));
        Assert.Equal(shards[0].Sha256.ToByteArray(), missing.ArtifactHash);
    }

    [Fact]
    public async Task Missing_requires_the_expected_root_identity()
    {
        using var f = new EngineArtifactFixture(); var manifest = f.Manifest(f.Shards());
        File.Delete(f.Source(manifest));
        var missing = await Assert.ThrowsAsync<MissingEngineArtifactException>(() => f.ValidateAsync(manifest, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(manifest.Sha256.ToByteArray(), missing.ArtifactHash);
        File.WriteAllText(Path.Combine(f.Root, ".corfedo-root-id"), Guid.NewGuid().ToString("D"));
        // Controlled backing-directory substitution, not a kernel mount fault.
        var unavailable = await Assert.ThrowsAnyAsync<IOException>(() => f.ValidateAsync(manifest, cancellationToken: TestContext.Current.CancellationToken));
        Assert.IsNotType<MissingEngineArtifactException>(unavailable);
    }

    [Fact]
    public async Task Validation_uses_the_attempt_byte_cap_even_if_current_configuration_is_larger()
    {
        using var f = new EngineArtifactFixture(); var members = f.Shards(); var manifest = f.Manifest(members);
        var total = members.Sum(x => checked((long)x.SizeBytes)) + checked((long)manifest.SizeBytes);
        await Assert.ThrowsAsync<ArtifactValidationException>(() => f.Storage.ValidateAsync(manifest, f.Content, "shared", f.Prefix, false, TestContext.Current.CancellationToken, total - 1));
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("size")]
    [InlineData("format")]
    [InlineData("identity")]
    [InlineData("kind")]
    [InlineData("backend")]
    [InlineData("prefix")]
    [InlineData("traversal")]
    [InlineData("absolute")]
    [InlineData("invalid-id")]
    public async Task Rejects_untrusted_reference(string scenario)
    {
        using var f = new EngineArtifactFixture(); var manifest = f.Manifest(f.Shards());
        switch (scenario)
        {
            case "hash": manifest.Sha256 = ByteString.CopyFrom(new byte[32]); break;
            case "size": manifest.SizeBytes++; break;
            case "format": manifest.FormatVersion = 2; break;
            case "identity": manifest.Content.RepositoryId++; break;
            case "kind": manifest.Kind = ArtifactKind.Shard; break;
            case "backend": manifest.Location.Backend = "untrusted"; break;
            case "prefix": manifest.Location.Key = f.Prefix + "suffix/file"; break;
            case "traversal": manifest.Location.Key = f.Prefix + "/../file"; break;
            case "absolute": manifest.Location.Key = "/absolute/file"; break;
            case "invalid-id": manifest.ArtifactId = ByteString.CopyFrom(new byte[15]); break;
        }
        await Assert.ThrowsAsync<ArtifactValidationException>(() => f.ValidateAsync(manifest, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("magic")]
    [InlineData("version")]
    [InlineData("capabilities")]
    [InlineData("section-count")]
    [InlineData("reserved")]
    [InlineData("section-id")]
    [InlineData("section-flags")]
    [InlineData("gap")]
    [InlineData("overflow")]
    [InlineData("trailing")]
    [InlineData("invalid-json")]
    [InlineData("header-id")]
    public async Task Rejects_invalid_container_even_with_matching_hash_and_size(string scenario)
    {
        using var f = new EngineArtifactFixture(); var manifest = f.Manifest(f.Shards()); var bytes = File.ReadAllBytes(f.Source(manifest));
        switch (scenario)
        {
            case "magic": bytes[0] = 0; break;
            case "version": bytes[8] = 2; break;
            case "capabilities": bytes[12] = 3; break;
            case "section-count": bytes[16] = 5; break;
            case "reserved": bytes[20] = 1; break;
            case "section-id": bytes[24] = 2; break;
            case "section-flags": bytes[28] = 1; break;
            case "gap": bytes[32]++; break;
            case "overflow": BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(40, 8), ulong.MaxValue); break;
            case "trailing": bytes = [.. bytes, 1]; break;
            // The payload follows the 72-byte header and directory and the 112-byte identity record.
            case "invalid-json": bytes[184] = 0; break;
            case "header-id": manifest.ArtifactId = EngineGuid.ToBytes(Guid.NewGuid()); break;
        }
        f.Replace(manifest, bytes);
        await Assert.ThrowsAsync<ArtifactValidationException>(() => f.ValidateAsync(manifest, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Accepts_a_shard_with_a_sha256_revision()
    {
        using var f = new EngineArtifactFixture();
        f.Content.SourceRevision = new string('c', 64);
        var manifest = f.Manifest(f.Shards());
        var result = await f.ValidateAsync(manifest, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(3, result.Artifacts.Count);
    }

    // Every build detects credentials: the dataset is accepted complete or empty, with its one artifact.
    [Theory]
    [InlineData("Empty")]
    [InlineData("Complete")]
    public async Task Accepts_the_credentials_dataset_complete_or_empty(string status)
    {
        using var f = new EngineArtifactFixture(); var credentials = f.Credentials();
        var manifest = f.Manifest([.. f.Shards(), credentials], mutate: body => body["credentials"] = status);
        var result = await f.ValidateAsync(manifest, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(Enum.Parse<DatasetStatus>(status), result.Manifest.Credentials);
        Assert.Contains(credentials, result.Artifacts);
    }

    [Theory]
    [InlineData("missing-partition")]
    [InlineData("duplicate-partition")]
    [InlineData("mixed-count")]
    [InlineData("duplicate-id")]
    [InlineData("duplicate-location")]
    [InlineData("foreign-build")]
    [InlineData("foreign-revision")]
    [InlineData("foreign-prefix")]
    [InlineData("missing-dataset")]
    [InlineData("unexpected-dataset")]
    [InlineData("recursive-manifest")]
    [InlineData("unknown-field")]
    [InlineData("missing-commit-date")]
    [InlineData("null-commit-date")]
    [InlineData("fractional-commit-date")]
    [InlineData("out-of-range-commit-date")]
    [InlineData("missing-credentials-status")]
    [InlineData("disabled-credentials")]
    [InlineData("missing-credentials-artifact")]
    [InlineData("duplicate-credentials-artifact")]
    [InlineData("shard-without-resident-bytes")]
    [InlineData("credentials-with-resident-bytes")]
    [InlineData("missing-resident-bytes")]
    [InlineData("diagnostic-counts-out-of-order")]
    [InlineData("duplicate-diagnostic-count")]
    [InlineData("zero-diagnostic-count")]
    [InlineData("per-file-diagnostics")]
    public async Task Rejects_incomplete_conflicting_or_foreign_manifest_members(string scenario)
    {
        using var f = new EngineArtifactFixture(); var shards = f.Shards(); var artifacts = shards.ToList();
        switch (scenario)
        {
            case "missing-partition": artifacts.RemoveAt(1); break;
            case "duplicate-partition": shards[1].Partition.Ordinal = 0; break;
            case "mixed-count": shards[1].Partition.Count = 3; break;
            case "duplicate-id": shards[1].ArtifactId = shards[0].ArtifactId; break;
            case "duplicate-location": shards[1].Location = shards[0].Location.Clone(); break;
            case "foreign-build": shards[1].Content.Build.Attempt++; break;
            case "foreign-revision": shards[1].Content.SourceRevision = new string('b', 40); break;
            case "foreign-prefix": shards[1].Location.Key = "attempts/another/file"; break;
            case "unexpected-dataset": artifacts.Add(f.Write(ArtifactKind.Dependencies)); break;
            case "recursive-manifest": artifacts.Add(f.Manifest(shards)); break;
            case "duplicate-credentials-artifact": artifacts.AddRange([f.Credentials(), f.Credentials()]); break;
            case "shard-without-resident-bytes": shards[1].ResidentBytes = 0; break;
            case "credentials-with-resident-bytes": var credentials = f.Credentials(); credentials.ResidentBytes = 1; artifacts.Add(credentials); break;
        }
        Action<System.Text.Json.Nodes.JsonObject>? mutate = scenario switch
        {
            "unknown-field" => body => body["unknown"] = 1,
            "missing-commit-date" => body => body.Remove("committed_at"),
            "null-commit-date" => body => body["committed_at"] = null,
            "fractional-commit-date" => body => body["committed_at"] = 1.5,
            "out-of-range-commit-date" => body => body["committed_at"] = long.MaxValue,
            "missing-credentials-status" => body => body.Remove("credentials"),
            "disabled-credentials" => body => body["credentials"] = "Disabled",
            "missing-resident-bytes" => body => body["artifacts"]![0]!.AsObject().Remove("resident_bytes"),
            "diagnostic-counts-out-of-order" => body => body["diagnostic_counts"] = Counts(("file-omitted", 1), ("binary-policy", 2)),
            "duplicate-diagnostic-count" => body => body["diagnostic_counts"] = Counts(("binary-policy", 1), ("binary-policy", 1)),
            "zero-diagnostic-count" => body => body["diagnostic_counts"] = Counts(("binary-policy", 0)),
            "per-file-diagnostics" => body => body["diagnostic_counts"] = new System.Text.Json.Nodes.JsonArray(
                new System.Text.Json.Nodes.JsonObject { ["code"] = "binary-policy", ["count"] = 1, ["path"] = "assets/logo.png" }),
            "missing-credentials-artifact" => body => body["artifacts"]!.AsArray().Remove(
                body["artifacts"]!.AsArray().Single(x => (string?)x!["kind"] == nameof(ArtifactKind.Credentials))),
            _ => null
        };
        var manifest = f.Manifest(artifacts, scenario == "missing-dataset", mutate);
        await Assert.ThrowsAsync<ArtifactValidationException>(() => f.ValidateAsync(manifest, scenario == "missing-dataset", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejects_symbolic_links_in_files_and_parent_directories(bool parent)
    {
        using var f = new EngineArtifactFixture(); var manifest = f.Manifest(f.Shards());
        var path = parent ? Path.GetDirectoryName(f.Source(manifest))! : f.Source(manifest);
        var target = path + "-real";
        if (parent) { Directory.Move(path, target); Directory.CreateSymbolicLink(path, target); }
        else { File.Move(path, target); File.CreateSymbolicLink(path, target); }
        await Assert.ThrowsAsync<IOException>(() => f.ValidateAsync(manifest, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Cancellation_stops_validation()
    {
        using var f = new EngineArtifactFixture(); var manifest = f.Manifest(f.Shards());
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.ValidateAsync(manifest, cancellationToken: cancelled.Token));
    }

    [Theory]
    [InlineData("relative-root")]
    [InlineData("backend")]
    [InlineData("build-cap")]
    public void Requires_an_absolute_root_valid_backend_and_build_cap(string scenario)
    {
        using var f = new EngineArtifactFixture();
        var settings = scenario switch {
            "relative-root" => f.Settings with { Storage = f.Settings.Storage with { Disk = f.Settings.Storage.Disk with { Root = "relative" } } },
            "backend" => f.Settings with { Artifacts = f.Options with { Backend = "not valid" } },
            _ => f.Settings with { Artifacts = f.Options with { MaximumBuildBytes = 1 } } };
        Assert.Throws<InvalidOperationException>(() => settings.Create());
    }
}
