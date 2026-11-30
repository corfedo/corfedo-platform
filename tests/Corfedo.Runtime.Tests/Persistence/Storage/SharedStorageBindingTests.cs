using System.Security.Cryptography;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Persistence.Storage;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Corfedo.Runtime.Tests.Persistence.Storage;

/// <summary>A process's shared storage bound to the installation's storage identity (<see cref="SharedStorageBinding"/>), on disk.</summary>
[Trait("Category", "Integration")]
public sealed class SharedStorageBindingTests : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("corfedo-binding-").FullName;
    private PostgresDatabase _database = null!;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private StorageOptions Options => new() { Disk = new() { Root = _root } };
    private string Marker => Path.Combine(_root, StorageKeys.RootIdentityMarker);

    public async ValueTask InitializeAsync() => _database = await PostgresDatabase.CreateAsync();

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    private CorfedoDbContext Db() => new(ProductDatabaseOptions.Create(_database.ConnectionString), new() { Kind = DatabaseAccessKind.System });

    // The process reads the claim over the runtime credential, as Control and the Worker do.
    private async Task<SharedStorageBinding> BindingAsync() =>
        new(Options, ProductDatabaseOptions.Create(await _database.CreateRuntimeConnectionAsync()), NullLogger<SharedStorageBinding>.Instance);

    private static Task PutAsync(IStorageDriver storage, string key) => storage.PutAsync(key, new MemoryStream([1]), SHA256.HashData([1]), Ct);

    private async Task ActivateAsync(Guid identity)
    {
        await File.WriteAllTextAsync(Marker, identity.ToString("D"), Ct);
        await using var db = Db();
        await SharedStorageClaims.ActivateAsync(db, Options, identity, Ct);
    }

    // Before a configuration has completed the process starts, its storage calls fail as not configured and it hands out no storage
    // authority; a pending claim is not configured either. Once the claim is active, the same process uses the namespace.
    [Fact]
    public async Task Storage_is_not_configured_until_the_claim_is_active()
    {
        using var binding = await BindingAsync();
        await binding.StartAsync(Ct);
        Assert.False(await binding.ActiveAsync(Ct));
        Assert.False(await binding.ReadyAsync(Ct));
        Assert.Contains("not configured", (await Assert.ThrowsAsync<IOException>(() => binding.HeadAsync("attempts/a", Ct))).Message);
        await Assert.ThrowsAsync<IOException>(() => binding.VerifyAsync(Ct));
        Assert.Throws<IOException>(() => binding.Volume());

        var identity = Guid.NewGuid();
        await File.WriteAllTextAsync(Marker, identity.ToString("D"), Ct);
        await using (var db = Db()) await SharedStorageClaims.PendAsync(db, Options, identity, Ct);
        Assert.False(await binding.ReadyAsync(Ct));
        await Assert.ThrowsAsync<IOException>(() => PutAsync(binding, "attempts/a"));

        await using (var db = Db()) await SharedStorageClaims.ActivateAsync(db, Options, identity, Ct);
        Assert.True(await binding.ActiveAsync(Ct));
        Assert.True(await binding.ReadyAsync(Ct));
        await PutAsync(binding, "attempts/a");
        Assert.Equal(["attempts/a"], await binding.ListAsync("attempts/", Ct).Select(x => x.Key).ToListAsync(Ct));
        await binding.VerifyAsync(Ct);
        Assert.NotNull(binding.Volume());
    }

    // A namespace whose marker cannot be read yet is unavailable and retried; a marker of another identity closes the process's storage
    // for good, even after the marker is restored.
    [Fact]
    public async Task A_marker_of_another_identity_found_after_startup_fails_all_further_storage_work()
    {
        var identity = Guid.NewGuid();
        await ActivateAsync(identity);
        File.Delete(Marker);
        using var binding = await BindingAsync();
        Assert.False(await binding.ReadyAsync(Ct));
        await File.WriteAllTextAsync(Marker, identity.ToString("D"), Ct);
        Assert.True(await binding.ReadyAsync(Ct));
        await PutAsync(binding, "attempts/a");
        await PutAsync(binding, "attempts/b");
        // Admission verifies the marker every time: a namespace without it, such as an unmounted volume, grants nothing until it is back.
        File.Delete(Marker);
        Assert.False(await binding.ReadyAsync(Ct));
        await File.WriteAllTextAsync(Marker, identity.ToString("D"), Ct);
        Assert.True(await binding.ReadyAsync(Ct));

        // A listing in progress stops once the process's storage has failed.
        await using var listing = binding.ListAsync("attempts/", Ct).GetAsyncEnumerator(Ct);
        Assert.True(await listing.MoveNextAsync());
        await File.WriteAllTextAsync(Marker, Guid.NewGuid().ToString("D"), Ct);
        Assert.False(await binding.ReadyAsync(Ct));
        await Assert.ThrowsAsync<IOException>(async () => await listing.MoveNextAsync());
        Assert.Contains("closed for this process", (await Assert.ThrowsAsync<IOException>(() => binding.HeadAsync("attempts/a", Ct))).Message);
        await File.WriteAllTextAsync(Marker, identity.ToString("D"), Ct);
        Assert.False(await binding.ReadyAsync(Ct));
        await Assert.ThrowsAsync<IOException>(() => binding.HeadAsync("attempts/a", Ct));
        await Assert.ThrowsAsync<IOException>(() => binding.ActiveAsync(Ct));
        await Assert.ThrowsAsync<IOException>(() => binding.VerifyAsync(Ct));
    }

    // The process keeps the identity it bound; verification reads the claim again and fails on any difference.
    [Fact]
    public async Task Verification_fails_when_the_stored_identity_changes_after_binding()
    {
        var identity = Guid.NewGuid();
        await ActivateAsync(identity);
        using var binding = await BindingAsync();
        await binding.StartAsync(Ct);
        await binding.VerifyAsync(Ct);
        var other = Guid.NewGuid();
        await ActivateAsync(other);
        Assert.Contains(other.ToString("D"), (await Assert.ThrowsAsync<IOException>(() => binding.VerifyAsync(Ct))).Message);
        await Assert.ThrowsAsync<IOException>(() => binding.HeadAsync("attempts/a", Ct));
    }

    [Fact]
    public async Task An_active_claim_for_another_target_closes_the_process_storage()
    {
        await using (var db = Db())
            await SharedStorageClaims.ActivateAsync(db, new() { Disk = new() { Root = "/elsewhere" } }, Guid.NewGuid(), Ct);
        using var binding = await BindingAsync();
        Assert.Contains("belongs to disk storage at /elsewhere", (await Assert.ThrowsAsync<IOException>(() => binding.StartAsync(Ct))).Message);
        Assert.False(await binding.ReadyAsync(Ct));
    }
}
