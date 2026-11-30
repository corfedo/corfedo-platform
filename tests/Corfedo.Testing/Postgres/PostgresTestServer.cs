using System.Security.Cryptography;
using Corfedo.Runtime.Persistence;
using Corfedo.Testing.Containers;
using Docker.DotNet;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Corfedo.Testing.Postgres;

/// <summary>
/// One disposable PostgreSQL container per test process, with a shared admin pool and an immutable, schema-complete
/// template that every test database clones.
/// </summary>
/// <remarks>
/// Containers start from a local image whose data directory already holds the migrated template. The image tag is a hash of
/// the assemblies that define the schema, so the first test process after a schema change builds it once and later processes
/// skip initdb and migration.
/// </remarks>
internal sealed class PostgresTestServer
{
    private const string ImageRepository = "corfedo-test-postgres";
    // Outside the image's declared volume, so the committed image keeps the initialized data directory.
    private const string DataDirectory = "/var/lib/corfedo-test-postgres";
    private static readonly string[] SchemaAssemblies = ["Corfedo.Data.dll", "Corfedo.Runtime.dll", "Npgsql*.dll",
        "Microsoft.EntityFrameworkCore*.dll", "Corfedo.Work*.dll"];
    private static readonly Lazy<Task<PostgresTestServer>> Shared = new(InitializeAsync);
    public NpgsqlDataSource Admin { get; }
    public string ConnectionString { get; }
    public string Template { get; } = "corfedo_test_template";

    private PostgresTestServer(string connection)
    {
        ConnectionString = connection;
        Admin = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(connection)
        { Pooling = true, MinPoolSize = 0, MaxPoolSize = 8 }.ConnectionString);
    }

    public static Task<PostgresTestServer> GetAsync() => Shared.Value;

    private static async Task<PostgresTestServer> InitializeAsync()
    {
        var image = $"{ImageRepository}:{SchemaFingerprint()}";
        using (var docker = TestcontainersSettings.OS.DockerEndpointAuthConfig.GetDockerClientBuilder(ResourceReaper.DefaultSessionId).Build())
        {
            if (!await ImageExistsAsync(docker, image))
            {
                await using var exclusive = await LockAsync(image);
                if (!await ImageExistsAsync(docker, image)) await BuildImageAsync(docker, image);
            }
        }
        var container = await StartContainerAsync(image, cleanUp: true, dataVolume: true);
        return new PostgresTestServer(Connection(container));
    }

    private static async Task BuildImageAsync(DockerClient docker, string image)
    {
        // The build container must outlive this session's resource reaper, which removes images carrying its session label.
        var container = await StartContainerAsync(TestImages.Postgres, cleanUp: false, dataVolume: false);
        try
        {
            var server = new PostgresTestServer(Connection(container));
            await using (server.Admin)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                await using (var create = server.Admin.CreateCommand($"CREATE DATABASE {server.Template} TEMPLATE template0 STRATEGY WAL_LOG"))
                    await create.ExecuteNonQueryAsync(timeout.Token);
                // Every schema owner must close its sessions before PostgreSQL can clone the template.
                var templateConnection = new NpgsqlConnectionStringBuilder(server.ConnectionString)
                { Database = server.Template, Pooling = false }.ConnectionString;
                await SchemaMigration.ApplyAsync(new(templateConnection), timeout.Token);
                await using (var freeze = server.Admin.CreateCommand($"ALTER DATABASE {server.Template} ALLOW_CONNECTIONS false IS_TEMPLATE true"))
                    await freeze.ExecuteNonQueryAsync(timeout.Token);
            }
            NpgsqlConnection.ClearAllPools();
            // A clean shutdown checkpoints the data directory before it is committed.
            await container.StopAsync();
            var tag = image.Split(':');
            await docker.Images.CommitContainerChangesAsync(new() { ContainerID = container.Id, RepositoryName = tag[0], Tag = tag[1] });
        }
        finally
        {
            await container.DisposeAsync();
            await docker.Containers.RemoveContainerAsync(container.Id, new() { Force = true });
        }
        await RemoveStaleImagesAsync(docker, image);
    }

    // Images of earlier schemas are removed after a day; images that running containers still use stay.
    private static async Task RemoveStaleImagesAsync(DockerClient docker, string current)
    {
        var images = await docker.Images.ListImagesAsync(new()
        { Filters = new Dictionary<string, IDictionary<string, bool>> { ["reference"] = new Dictionary<string, bool> { [ImageRepository] = true } } });
        foreach (var stale in images.Where(x => x.RepoTags?.Contains(current) != true && x.Created < DateTime.UtcNow.AddDays(-1)))
        {
            try { await docker.Images.DeleteImageAsync(stale.ID, new()); }
            catch (DockerApiException) { }
        }
    }

    private static async Task<bool> ImageExistsAsync(DockerClient docker, string image)
    {
        try { await docker.Images.InspectImageAsync(image); return true; }
        catch (DockerImageNotFoundException) { return false; }
    }

    // Parallel test processes wait for the first one to build the image instead of each building their own.
    private static async Task<FileStream> LockAsync(string image)
    {
        var path = Path.Combine(Path.GetTempPath(), image.Replace(':', '-') + ".lock");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        while (true)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { await Task.Delay(200, timeout.Token); }
        }
    }

    private static string SchemaFingerprint()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(System.Text.Encoding.UTF8.GetBytes(TestImages.Postgres + DataDirectory));
        foreach (var file in SchemaAssemblies.SelectMany(pattern => Directory.GetFiles(AppContext.BaseDirectory, pattern))
                     .Distinct().Order(StringComparer.Ordinal))
            hash.AppendData(File.ReadAllBytes(file));
        return Convert.ToHexStringLower(hash.GetHashAndReset())[..16];
    }

    private static string Connection(PostgreSqlContainer container) =>
        new NpgsqlConnectionStringBuilder(container.GetConnectionString()) { Timeout = 5, CommandTimeout = 30 }.ConnectionString;

    // Docker assigns host ports from the bottom of the ephemeral range, where the TIME-WAIT sockets of other test processes'
    // database connections occupy blocks wider than its ten allocation attempts. A random port below that range never collides
    // with client connections; one taken by another listener fails the start and the next attempt picks another.
    //
    // A test server's data directory is a volume that Docker fills from the image. Left in the image layer on overlayfs, the
    // first write open of each file copies it up, and a backend that opens the same file meanwhile fails with "Interrupted
    // system call" when a latch signal arrives during its wait; PostgreSQL does not retry that open. The build container keeps
    // its data directory in the container layer so the commit captures it.
    private static async Task<PostgreSqlContainer> StartContainerAsync(string image, bool cleanUp, bool dataVolume)
    {
        for (var attempt = 1; ; attempt++)
        {
            // Durability is irrelevant for disposable data; the container is removed when the test process exits.
            var builder = new PostgreSqlBuilder(image)
                .WithPortBinding(Random.Shared.Next(20_000, 32_768), PostgreSqlBuilder.PostgreSqlPort)
                .WithEnvironment("PGDATA", DataDirectory)
                .WithCleanUp(cleanUp)
                .WithCommand("-c", "max_connections=300", "-c", "fsync=off", "-c", "synchronous_commit=off", "-c", "full_page_writes=off");
            if (dataVolume) builder = builder.WithVolumeMount(new VolumeBuilder().WithCleanUp(cleanUp).Build(), DataDirectory);
            var container = builder.Build();
            try
            {
                await container.StartAsync();
                return container;
            }
            catch (DockerApiException error) when (attempt < 3 && (error.Message.Contains("address already in use", StringComparison.Ordinal)
                || error.Message.Contains("port is already allocated", StringComparison.Ordinal)))
            {
                await container.DisposeAsync();
            }
            catch
            {
                await container.DisposeAsync();
                throw;
            }
        }
    }
}
