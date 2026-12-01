using System.Net;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Persistence.Storage;
using Corfedo.Testing.Containers;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Runtime.Tests.Persistence.Storage;

/// <summary>
/// How <c>artifact-storage configure</c> claims the shared storage namespace for the installation (<see cref="SharedStorageIdentity"/>),
/// on a disk namespace unless a test names S3.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SharedStorageIdentityTests : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("corfedo-claim-").FullName;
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

    private async Task<Data.Entities.System.SharedStorageClaim?> ClaimRowAsync()
    {
        await using var db = Db();
        return await db.SharedStorageClaims.AsNoTracking().SingleOrDefaultAsync(Ct);
    }

    private async Task<Guid> ClaimAsync(StorageOptions? options = null, bool holdsStorage = false)
    {
        await using var db = Db();
        return await SharedStorageIdentity.ClaimAsync(db, options ?? Options, holdsStorage, Ct);
    }

    private async Task<string> RefusedAsync(StorageOptions? options = null, bool holdsStorage = false) =>
        (await Assert.ThrowsAsync<OperationFailure>(() => ClaimAsync(options, holdsStorage))).Message;

    // An empty namespace, apart from a filesystem's lost+found, gets a pending claim and a marker; the claim is active once activated.
    [Fact]
    public async Task An_empty_namespace_is_claimed_pending_with_its_marker_and_activated_once()
    {
        Directory.CreateDirectory(Path.Combine(_root, "lost+found"));
        var identity = await ClaimAsync();
        Assert.Equal(identity.ToString("D"), await File.ReadAllTextAsync(Marker, Ct));
        var claim = await ClaimRowAsync();
        Assert.Equal((identity, "Disk", _root, null), (claim!.Identity, claim.Driver, claim.Location, claim.ActivatedAt));
        await using (var db = Db()) Assert.Null(await SharedStorageIdentity.ActiveAsync(db, Options, Ct));
        // A repeated configuration finds its own marker and continues with the same identity.
        Assert.Equal(identity, await ClaimAsync());

        await using (var db = Db())
        {
            Assert.True(await SharedStorageIdentity.ActivateAsync(db, identity, Ct));
            Assert.False(await SharedStorageIdentity.ActivateAsync(db, identity, Ct));
            Assert.Equal(identity, await SharedStorageIdentity.ActiveAsync(db, Options, Ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => SharedStorageIdentity.ActivateAsync(db, Guid.NewGuid(), Ct));
        }
        Assert.Equal(identity, await ClaimAsync());
    }

    [Fact]
    public async Task A_namespace_with_another_installations_marker_is_refused_before_any_change()
    {
        var foreign = Guid.NewGuid();
        await File.WriteAllTextAsync(Marker, foreign.ToString("D"), Ct);
        var message = await RefusedAsync();
        Assert.Contains($"The storage holds the marker of another installation ({foreign:D})", message);
        Assert.Contains("Use an unused directory.", message);
        Assert.Null(await ClaimRowAsync());
        Assert.Equal(foreign.ToString("D"), await File.ReadAllTextAsync(Marker, Ct));
    }

    // Entries count whatever their size, so a zero-byte file keeps the namespace from being claimed.
    [Fact]
    public async Task A_namespace_with_entries_but_no_marker_is_refused()
    {
        Directory.CreateDirectory(Path.Combine(_root, "attempts"));
        await File.WriteAllBytesAsync(Path.Combine(_root, "attempts", "empty"), [], Ct);
        Assert.Contains("is not empty and has no marker", await RefusedAsync());
        Assert.Null(await ClaimRowAsync());
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task A_marker_that_holds_no_storage_identity_fails_the_inspection()
    {
        await File.WriteAllTextAsync(Marker, "not an identity", Ct);
        await Assert.ThrowsAsync<StorageIdentityMismatchException>(() => ClaimAsync());
        Assert.Null(await ClaimRowAsync());
    }

    [Fact]
    public async Task A_claimed_namespace_whose_marker_differs_is_refused()
    {
        var identity = await ClaimAsync();
        var other = Guid.NewGuid();
        await File.WriteAllTextAsync(Marker, other.ToString("D"), Ct);
        var message = await RefusedAsync();
        Assert.Contains($"({other:D}), not this installation's storage identity {identity:D}", message);
        Assert.Equal(identity, (await ClaimRowAsync())!.Identity);
    }

    // A configuration that stopped between its claim and the marker is repeated: the namespace is still empty, so the pending
    // claim's marker is written, and the staging file a stopped marker write leaves is not an entry. Once the namespace has other
    // entries, the pending claim no longer gets its marker.
    [Fact]
    public async Task A_pending_claim_without_a_marker_is_completed_only_while_the_namespace_is_empty()
    {
        var identity = Guid.NewGuid();
        await using (var db = Db()) await SharedStorageClaims.PendAsync(db, Options, identity, Ct);
        await File.WriteAllTextAsync(Path.Combine(_root, ".corfedo-root-id.staging-stopped"), "partial", Ct);
        Assert.Equal(identity, await ClaimAsync());
        Assert.Equal(identity.ToString("D"), await File.ReadAllTextAsync(Marker, Ct));
        // A configuration removes only its own staging file.
        Assert.Equal(["partial"], Directory.GetFiles(_root, ".corfedo-root-id.staging-*").Select(File.ReadAllText));

        File.Delete(Marker);
        await File.WriteAllBytesAsync(Path.Combine(_root, "written-meanwhile"), [1], Ct);
        Assert.Contains("is not empty and has no marker", await RefusedAsync());
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task An_active_claim_whose_marker_is_missing_fails_closed()
    {
        var identity = Guid.NewGuid();
        await using (var db = Db()) await SharedStorageClaims.ActivateAsync(db, Options, identity, Ct);
        var message = await RefusedAsync();
        Assert.Contains($"The storage marker of this installation ({identity:D}) is missing", message);
        Assert.Contains("Restore the marker, or use a new database and an empty directory", message);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task A_claim_stays_with_the_target_it_was_made_for()
    {
        var identity = await ClaimAsync();
        var elsewhere = Directory.CreateTempSubdirectory("corfedo-claim-other-").FullName;
        try
        {
            var moved = new StorageOptions { Disk = new() { Root = elsewhere } };
            Assert.Contains($"{identity:D} belongs to disk storage at {_root}, not to disk storage at {elsewhere}", await RefusedAsync(moved));
            Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
            await using var db = Db();
            await Assert.ThrowsAsync<OperationFailure>(() => SharedStorageIdentity.ActiveAsync(db, moved, Ct));
        }
        finally { Directory.Delete(elsewhere, recursive: true); }
    }

    // On S3 the store is probed before the marker is created; the probe leaves nothing behind, and another prefix of the bucket is
    // another namespace that the installation's claim does not cover.
    [Fact]
    public async Task An_empty_S3_prefix_is_probed_and_marked()
    {
        var server = await S3TestServer.GetAsync();
        var options = await server.CreateBucketAsync(prefix: "installation");
        var identity = await ClaimAsync(options);
        using (var driver = S3StorageDriver.Create(options, identity))
        {
            await driver.VerifyAsync(Ct);
            Assert.Empty(await driver.ListAsync("", Ct).ToListAsync(Ct));
        }
        var row = (await ClaimRowAsync())!;
        Assert.Equal(("S3", options.S3.ServiceUrl!.TrimEnd('/'), options.S3.Bucket, "installation"), (row.Driver, row.Endpoint, row.Location, row.Prefix));
        Assert.Contains($"belongs to S3 bucket {options.S3.Bucket}, prefix installation,", await RefusedAsync(options with { S3 = options.S3 with { Prefix = "other" } }));
        // The claim names the endpoint too: the same bucket and prefix on another service is another target.
        Assert.Contains($"not to S3 bucket {options.S3.Bucket}, prefix installation, at http://other.invalid:9000",
            await RefusedAsync(options with { S3 = options.S3 with { ServiceUrl = "http://other.invalid:9000" } }));
    }

    // A probe that stopped leaves objects under the reserved prefix of its claim; they do not make the namespace non-empty for the
    // pending claim and its next probe removes them. Anything else under the reserved prefix, such as another installation's namespace
    // there, is content.
    [Fact]
    public async Task S3_probe_residue_of_the_pending_claim_is_removed_and_other_objects_keep_a_namespace_unclaimed()
    {
        var server = await S3TestServer.GetAsync();
        var options = await server.CreateBucketAsync(prefix: "installation");
        var identity = Guid.NewGuid();
        await using (var db = Db()) await SharedStorageClaims.PendAsync(db, options, identity, Ct);
        await server.Admin.PutObjectAsync(new() { BucketName = options.S3.Bucket, Key = $"installation/.corfedo-probe/{identity:D}/stopped", ContentBody = "x" }, Ct);
        Assert.Equal(identity, await ClaimAsync(options));
        Assert.Equal(0, (await server.Admin.ListObjectsV2Async(new() { BucketName = options.S3.Bucket, Prefix = "installation/.corfedo-probe/" }, Ct)).KeyCount ?? 0);
        using (var driver = S3StorageDriver.Create(options, identity)) await driver.VerifyAsync(Ct);

        await using (var db = Db()) await db.Database.ExecuteSqlRawAsync("DELETE FROM system.shared_storage", Ct);
        foreach (var key in new[] { "written", ".corfedo-probe/child/.corfedo-root-id" })
        {
            var other = await server.CreateBucketAsync(prefix: "installation");
            await server.Admin.PutObjectAsync(new() { BucketName = other.S3.Bucket, Key = "installation/" + key, ContentBody = "" }, Ct);
            Assert.Contains("is not empty and has no marker", await RefusedAsync(other));
            Assert.Equal(1, (await server.Admin.ListObjectsV2Async(new() { BucketName = other.S3.Bucket }, Ct)).KeyCount);
        }
    }

    // An active claim never writes its marker again; an equal marker is only made durable. Writing the marker, or any entry
    // of the root, moves the modification time of the marker or the root to now, so times set far in the past show that
    // nothing was written, for any user.
    [Fact]
    public async Task An_active_claim_with_its_marker_writes_nothing()
    {
        var identity = Guid.NewGuid();
        await File.WriteAllTextAsync(Marker, identity.ToString("D"), Ct);
        await using (var db = Db()) await SharedStorageClaims.ActivateAsync(db, Options, identity, Ct);
        var past = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Marker, past);
        Directory.SetLastWriteTimeUtc(_root, past);
        Assert.Equal(identity, await ClaimAsync());
        Assert.Equal((past, past), (File.GetLastWriteTimeUtc(Marker), Directory.GetLastWriteTimeUtc(_root)));
        Assert.Equal([Marker], Directory.GetFileSystemEntries(_root));
    }

    // With credentials limited to the prefix, AWS answers 403 for a missing key. An authorised listing of the exact key shows whether
    // it exists: for the marker, absence lets inspection go on and a listed marker is a permission error; for the marker of the parent
    // prefix, which a head checks, a listed one refuses the namespace as nested. The store here answers like AWS and lists one entry
    // under the prefix.
    [Theory]
    [InlineData("absent")]
    [InlineData("marker")]
    [InlineData("parent")]
    public async Task A_denied_read_or_head_is_absence_only_when_a_listing_of_the_key_shows_none(string listed)
    {
        var builder = WebApplication.CreateEmptyBuilder(new());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        await using var store = builder.Build();
        store.Run(context => AwsLikeAsync(context, listed));
        await store.StartAsync(Ct);
        var credentials = Path.Combine(_root, "..", $"corfedo-credentials-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(credentials, """{"access_key":"key","secret_key":"secret"}""", Ct);
        try
        {
            var options = new StorageOptions { Driver = StorageDriver.S3, S3 = new() { Bucket = "corfedo-artifacts", Prefix = "installation", Region = "us-east-1",
                ServiceUrl = store.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single(), ForcePathStyle = true,
                CredentialsFile = Path.GetFullPath(credentials) } };
            switch (listed)
            {
                case "marker":
                    Assert.Contains("refused reading the storage marker, which exists", (await Assert.ThrowsAsync<IOException>(() => ClaimAsync(options))).Message);
                    break;
                case "parent":
                    Assert.Contains("lies inside the storage at corfedo-artifacts, which holds a marker", await RefusedAsync(options));
                    break;
                default:
                    Assert.Contains("is not empty and has no marker", await RefusedAsync(options));
                    break;
            }
            Assert.Null(await ClaimRowAsync());
        }
        finally { File.Delete(credentials); }
    }

    // Every get and head of a key is denied; a listing shows the entry under the prefix and the key the scenario names.
    private static async Task AwsLikeAsync(HttpContext context, string listed)
    {
        const string Namespace = "http://s3.amazonaws.com/doc/2006-03-01/";
        var request = context.Request;
        context.Response.ContentType = "application/xml";
        if (request.Query.ContainsKey("versioning")) { await context.Response.WriteAsync($"<VersioningConfiguration xmlns=\"{Namespace}\"/>"); return; }
        if (request.Query["list-type"] == "2")
        {
            var prefix = request.Query["prefix"].ToString();
            string[] keys = prefix switch
            {
                "installation/.corfedo-root-id" => listed == "marker" ? [prefix] : [],
                ".corfedo-root-id" => listed == "parent" ? [prefix] : [],
                "installation/" => ["installation/entry"],
                _ => []
            };
            await context.Response.WriteAsync($"<ListBucketResult xmlns=\"{Namespace}\"><Name>corfedo-artifacts</Name><Prefix>{prefix}</Prefix>"
                + $"<KeyCount>{keys.Length}</KeyCount><MaxKeys>1000</MaxKeys><IsTruncated>false</IsTruncated>"
                + string.Concat(keys.Select(x => $"<Contents><Key>{x}</Key><Size>0</Size></Contents>")) + "</ListBucketResult>");
            return;
        }
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        if (request.Method != HttpMethods.Head) await context.Response.WriteAsync("<Error><Code>AccessDenied</Code><Message>Access Denied</Message></Error>");
    }

    // A symbolic link on the way to the root does not hide a marked directory that physically contains it.
    [Fact]
    public async Task A_root_reached_through_a_link_inside_a_marked_namespace_is_refused()
    {
        await File.WriteAllTextAsync(Marker, Guid.NewGuid().ToString("D"), Ct);
        var inner = Directory.CreateDirectory(Path.Combine(_root, "attempts", "inner")).FullName;
        var outside = Directory.CreateTempSubdirectory("corfedo-claim-link-").FullName;
        try
        {
            var link = Path.Combine(outside, "linked");
            Directory.CreateSymbolicLink(link, Path.GetDirectoryName(inner)!);
            Assert.Contains($"{Path.GetFileName(_root)}, which holds a marker", await RefusedAsync(new() { Disk = new() { Root = Path.Combine(link, "inner") } }));
            Assert.Empty(Directory.GetFileSystemEntries(inner));
        }
        finally { Directory.Delete(outside, recursive: true); }
    }

    // A namespace inside another installation's namespace would be swept by it, on disk below a marked directory and on S3 below a
    // marked prefix.
    [Fact]
    public async Task A_namespace_inside_a_marked_namespace_is_refused()
    {
        await File.WriteAllTextAsync(Marker, Guid.NewGuid().ToString("D"), Ct);
        var inner = Directory.CreateDirectory(Path.Combine(_root, "attempts", "inner")).FullName;
        Assert.Contains($"{Path.GetFileName(_root)}, which holds a marker", await RefusedAsync(new() { Disk = new() { Root = inner } }));
        Assert.Empty(Directory.GetFileSystemEntries(inner));

        var server = await S3TestServer.GetAsync();
        var outer = await server.CreateBucketAsync(prefix: "outer");
        await server.MarkAsync(outer, Guid.NewGuid());
        Assert.Contains($"lies inside the storage at {outer.S3.Bucket}/outer", await RefusedAsync(outer with { S3 = outer.S3 with { Prefix = "outer/attempts/inner" } }));
        Assert.Null(await ClaimRowAsync());
    }

    // Artifact storage state without a claim belongs to storage configured before; a new claim would point it at other storage. With the
    // claim restored, configuration continues.
    [Fact]
    public async Task A_database_with_storage_state_and_no_claim_is_refused_until_its_claim_is_restored()
    {
        var message = await RefusedAsync(holdsStorage: true);
        Assert.Contains("or start with a new database and empty storage", message);
        Assert.Null(await ClaimRowAsync());
        Assert.False(File.Exists(Marker));

        var identity = Guid.NewGuid();
        await File.WriteAllTextAsync(Marker, identity.ToString("D"), Ct);
        await using (var db = Db()) await SharedStorageClaims.ActivateAsync(db, Options, identity, Ct);
        Assert.Equal(identity, await ClaimAsync(holdsStorage: true));
    }

    // A staging file that a stopped marker write left hard-linked to the marker shares its inode; a later configuration never reopens it,
    // so the marker keeps its identity.
    [Fact]
    public async Task A_staging_file_linked_to_the_marker_never_changes_it()
    {
        var identity = await ClaimAsync();
        var stopped = Path.Combine(_root, ".corfedo-root-id.staging-stopped");
        using (var link = System.Diagnostics.Process.Start("ln", [Marker, stopped])) await link.WaitForExitAsync(Ct);
        Assert.Equal(identity, await ClaimAsync());
        Assert.Equal(identity.ToString("D"), await File.ReadAllTextAsync(Marker, Ct));
        Assert.True(File.Exists(stopped));
    }

    // The runtime credential reads the claim; only the deployment credential writes it.
    [Fact]
    public async Task The_runtime_credential_reads_the_claim_and_cannot_write_it()
    {
        await using (var db = Db()) await SharedStorageClaims.ActivateAsync(db, Options, Guid.NewGuid(), Ct);
        await using var connection = new NpgsqlConnection(await _database.CreateRuntimeConnectionAsync());
        await connection.OpenAsync(Ct);
        await using (var read = new NpgsqlCommand("SELECT count(*) FROM system.shared_storage", connection))
            Assert.Equal(1L, await read.ExecuteScalarAsync(Ct));
        foreach (var write in new[] { "UPDATE system.shared_storage SET \"ActivatedAt\" = NULL", "DELETE FROM system.shared_storage" })
        {
            await using var command = new NpgsqlCommand(write, connection);
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Ct))).SqlState);
        }
    }
}
