using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Corfedo.Features.Indexing.Storage;
using Corfedo.Host.Commands;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Runtime.Persistence.Storage;
using Corfedo.Testing.Audit;
using Corfedo.Testing.Containers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Host.Tests.Commands;

[Trait("Category", "Integration")]
public sealed class ArtifactStorageCommandTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("corfedo-artifact-storage-").FullName;
    public void Dispose() => Directory.Delete(_directory, true);

    private static CorfedoDbContext Db(PostgresDatabase database) =>
        new(ProductDatabaseOptions.Create(database.ConnectionString), new() { Kind = DatabaseAccessKind.Migration });

    private async Task<TestProcessResult> RunAsync(string connection, string action, object configuration, string environment = "Production",
        IReadOnlyDictionary<string, string>? variables = null)
    {
        var file = Path.Combine(_directory, $"{action}-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(configuration), TestContext.Current.CancellationToken);
        var values = new Dictionary<string, string>(variables ?? new Dictionary<string, string>())
        {
            ["CORFEDO_ConnectionStrings__Migration"] = connection, ["DOTNET_ENVIRONMENT"] = environment
        };
        return await TestProcess.RunAsync("dotnet", [typeof(OAuthAdministrationCommand).Assembly.Location, "artifact-storage", action, "--configuration", file],
            values, "", TimeSpan.FromMinutes(2));
    }

    [Fact]
    public void Configuration_requires_a_volume_kind_and_a_limit_only_for_a_dedicated_volume()
    {
        var storage = new StorageOptions { Disk = new() { Root = "/storage" } };
        var artifacts = new EngineArtifactStorageOptions { MaximumBuildBytes = 1L << 30 };
        var shared = new ArtifactStorageConfiguration { Storage = storage, Artifacts = artifacts, Volume = ArtifactVolume.Shared, BudgetBytes = 4L << 30, HeadroomBytes = 1L << 30 };
        shared.Validate();
        new ArtifactStorageConfiguration { Storage = storage, Artifacts = artifacts, Volume = ArtifactVolume.Dedicated, BudgetBytes = 4L << 30, HeadroomBytes = 1L << 30, VolumeLimitBytes = 5L << 30 }.Validate();
        Assert.Contains("Volume", Assert.Throws<InvalidOperationException>(() => (shared with { Volume = null }).Validate()).Message);
        Assert.Contains("Only a dedicated artifact volume has a volume limit", Assert.Throws<InvalidOperationException>(() => (shared with { VolumeLimitBytes = 8L << 30 }).Validate()).Message);
        Assert.Throws<InvalidOperationException>(() => (shared with { Volume = ArtifactVolume.Dedicated, VolumeLimitBytes = 4L << 30 }).Validate());
        Assert.Throws<InvalidOperationException>(() => (shared with { BudgetBytes = (1L << 30) - 1 }).Validate());
        // A filesystem is a dedicated or shared volume; an object store is unbounded.
        Assert.Contains("filesystem", Assert.Throws<InvalidOperationException>(() => (shared with { Volume = ArtifactVolume.Unbounded }).Validate()).Message);
        var bucket = shared with { Storage = storage with { Driver = StorageDriver.S3, S3 = new() { Bucket = "corfedo-artifacts", Region = "eu-central-1" } } };
        Assert.Contains("Unbounded", Assert.Throws<InvalidOperationException>(() => bucket.Validate()).Message);
        var unbounded = bucket with { Volume = ArtifactVolume.Unbounded, HeadroomBytes = 0 };
        unbounded.Validate();
        Assert.Contains("volume limit", Assert.Throws<InvalidOperationException>(() => (unbounded with { VolumeLimitBytes = 8L << 30 }).Validate()).Message);
        // Headroom is space a filesystem keeps free; an object store reserves none.
        Assert.Contains("no headroom", Assert.Throws<InvalidOperationException>(() => (unbounded with { HeadroomBytes = 1L << 30 }).Validate()).Message);
        Assert.Contains("positive headroom", Assert.Throws<InvalidOperationException>(() => (shared with { HeadroomBytes = 0 }).Validate()).Message);
        Assert.Contains("positive headroom", Assert.Throws<InvalidOperationException>(() => (shared with { Volume = ArtifactVolume.Dedicated, VolumeLimitBytes = 8L << 30, HeadroomBytes = 0 }).Validate()).Message);
        var parsed = JsonSerializer.Deserialize<ArtifactStorageConfiguration>(
            """{"Storage":{"Driver":"Disk","Disk":{"Root":"/storage"}},"Artifacts":{"MaximumBuildBytes":1073741824},"Volume":"Shared"}""")!;
        Assert.Equal((ArtifactVolume.Shared, "/storage", 1L << 30), (parsed.Volume, parsed.Storage.Disk.Root, parsed.Artifacts.MaximumBuildBytes));
    }

    // The first configuration generates the storage identity, stores it as a pending claim and writes the marker before the volume
    // checks; a refused configuration is repeated and activates the same identity with the limits.
    [Fact]
    public async Task A_shared_volume_is_configured_only_when_free_space_covers_the_budget_and_status_reports_it()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        // Configuration is audited as the installation's system actor, which migrate creates.
        await using (var db = Db(database))
            await Corfedo.Features.Access.Setup.InstallationInitialization.EnsureAsync(db, TestContext.Current.CancellationToken);
        var root = Directory.CreateDirectory(Path.Combine(_directory, "artifacts")).FullName;
        var storage = new { Driver = "Disk", Disk = new { Root = root } };
        var artifacts = new { MaximumBuildBytes = 1L << 30 };
        var available = new DriveInfo(root).AvailableFreeSpace;

        var refused = await RunAsync(database.ConnectionString, "configure",
            new { Storage = storage, Artifacts = artifacts, Volume = "Shared", BudgetBytes = available * 2, HeadroomBytes = 1L << 20 });
        Assert.NotEqual(0, refused.ExitCode);
        Assert.Contains("short of the unused budget plus headroom", refused.Output);
        SharedStorageClaim pending;
        await using (var db = Db(database)) pending = await db.SharedStorageClaims.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(("Disk", root, null), (pending.Driver, pending.Location, pending.ActivatedAt));
        Assert.Equal(pending.Identity.ToString("D"), await File.ReadAllTextAsync(Path.Combine(root, ".corfedo-root-id"), TestContext.Current.CancellationToken));
        var notConfigured = await RunAsync(database.ConnectionString, "status", new { Storage = storage });
        Assert.Equal(1, notConfigured.ExitCode);
        // The operator process registers every Operator handler but only this command's services; the Development environment starts it too.
        var development = await RunAsync(database.ConnectionString, "status", new { Storage = storage }, environment: "Development");
        Assert.True(development.ExitCode == 1, development.Output);

        var configured = await RunAsync(database.ConnectionString, "configure",
            new { Storage = storage, Artifacts = artifacts, Volume = "Shared", BudgetBytes = 1L << 30, HeadroomBytes = 1L << 20 });
        Assert.True(configured.ExitCode == 0, configured.Output);
        await using (var db = Db(database))
        {
            var claim = await db.SharedStorageClaims.SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal(pending.Identity, claim.Identity);
            Assert.NotNull(claim.ActivatedAt);
            var audit = await db.AuditEvents.IgnoreQueryFilters().SingleAsync(x => x.Action == "indexing.storage.limits.changed", TestContext.Current.CancellationToken);
            Assert.Equal("""
                {"budgetBytes":{"from":null,"to":1073741824},"headroomBytes":{"from":null,"to":1048576},"maximumOutstanding":{"from":null,"to":32},"maximumOutstandingPerTenant":{"from":null,"to":8},"volume":{"from":null,"to":"shared"}}
                """, AuditJson.Canonical(audit.Detail));
        }
        var status = await RunAsync(database.ConnectionString, "status", new { Storage = storage });
        Assert.True(status.ExitCode == 0, status.Output);
        using var document = JsonDocument.Parse(status.StandardOutput);
        var space = document.RootElement;
        Assert.Equal(("Shared", 1L << 30, 1L << 20, 0L), (space.GetProperty("Volume").GetString(), space.GetProperty("BudgetBytes").GetInt64(),
            space.GetProperty("HeadroomBytes").GetInt64(), space.GetProperty("MeasuredBytes").GetInt64()));
        Assert.True(space.GetProperty("AvailableBytes").GetInt64() > 0);
        Assert.Equal(JsonValueKind.Null, space.GetProperty("Warning").ValueKind);
        // The same configuration again changes nothing.
        var again = await RunAsync(database.ConnectionString, "configure",
            new { Storage = storage, Artifacts = artifacts, Volume = "Shared", BudgetBytes = 1L << 30, HeadroomBytes = 1L << 20 });
        Assert.True(again.ExitCode == 0 && again.StandardOutput.Contains("unchanged", StringComparison.Ordinal), again.Output);

        // Configured limits without a claim belong to the storage they were configured for; an empty directory is not claimed for them.
        await using (var db = Db(database)) await db.Database.ExecuteSqlRawAsync("DELETE FROM system.shared_storage", TestContext.Current.CancellationToken);
        var empty = Directory.CreateDirectory(Path.Combine(_directory, "empty")).FullName;
        var orphaned = await RunAsync(database.ConnectionString, "configure",
            new { Storage = new { Driver = "Disk", Disk = new { Root = empty } }, Artifacts = artifacts, Volume = "Shared", BudgetBytes = 1L << 30, HeadroomBytes = 1L << 20 });
        Assert.Equal(1, orphaned.ExitCode);
        Assert.Contains("or start with a new database and empty storage", orphaned.Output);
        Assert.Empty(Directory.GetFileSystemEntries(empty));
    }

    // On S3 configuration probes the bucket and marks it with the identity it stores. Another installation's database is refused on that
    // namespace, and the installation keeps the namespace it claimed.
    [Fact]
    public async Task An_unbounded_S3_namespace_is_marked_on_configuration_and_belongs_to_one_installation()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        await using var other = await PostgresDatabase.CreateAsync();
        foreach (var each in new[] { database, other })
            await using (var db = Db(each))
                await Corfedo.Features.Access.Setup.InstallationInitialization.EnsureAsync(db, TestContext.Current.CancellationToken);
        var server = await S3TestServer.GetAsync();
        var options = await server.CreateBucketAsync(prefix: "installation");
        var artifacts = new { MaximumBuildBytes = 1L << 30 };

        var configured = await RunAsync(database.ConnectionString, "configure",
            new { Storage = options, Artifacts = artifacts, Volume = "Unbounded", BudgetBytes = 64L << 30 });
        Assert.True(configured.ExitCode == 0, configured.Output);
        Guid identity;
        await using (var db = Db(database)) identity = (await db.SharedStorageClaims.SingleAsync(TestContext.Current.CancellationToken)).Identity;
        using (var driver = S3StorageDriver.Create(options, identity))
        {
            await driver.VerifyAsync(TestContext.Current.CancellationToken);
            // The probe leaves nothing behind.
            Assert.Empty(await driver.ListAsync("", TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken));
        }
        var status = await RunAsync(database.ConnectionString, "status", new { Storage = options });
        Assert.True(status.ExitCode == 0, status.Output);
        using var document = JsonDocument.Parse(status.StandardOutput);
        Assert.Equal(("Unbounded", 64L << 30, 0L, 0L), (document.RootElement.GetProperty("Volume").GetString(),
            document.RootElement.GetProperty("BudgetBytes").GetInt64(), document.RootElement.GetProperty("HeadroomBytes").GetInt64(),
            document.RootElement.GetProperty("MeasuredBytes").GetInt64()));
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("AvailableBytes").ValueKind);

        // Another installation is refused on the namespace before any change, with the identity its marker holds.
        var foreign = await RunAsync(other.ConnectionString, "configure",
            new { Storage = options, Artifacts = artifacts, Volume = "Unbounded", BudgetBytes = 64L << 30 });
        Assert.Equal(1, foreign.ExitCode);
        Assert.Contains($"corfedo: The storage holds the marker of another installation ({identity:D})", foreign.Output);
        await using (var db = Db(other)) Assert.False(await db.SharedStorageClaims.AnyAsync(TestContext.Current.CancellationToken));
        // The installation's identity stays with its namespace: another prefix is refused for configuration and status.
        var moved = options with { S3 = options.S3 with { Prefix = "moved" } };
        var change = await RunAsync(database.ConnectionString, "configure", new { Storage = moved, Artifacts = artifacts, Volume = "Unbounded", BudgetBytes = 64L << 30 });
        Assert.Equal(1, change.ExitCode);
        Assert.Contains($"belongs to {options.Target()}", change.Output);
        Assert.NotEqual(0, (await RunAsync(database.ConnectionString, "status", new { Storage = moved })).ExitCode);
    }

    // Without a credentials file the S3 driver takes credentials from the default AWS chain. With a web identity token file and a role in
    // the environment, as a Kubernetes service account bound to an IAM role supplies them, the chain exchanges the token at STS, for which
    // the host's output must hold the STS client assembly, and signs storage requests with the credentials it receives. The test's
    // listener answers the exchange and refuses every storage request.
    [Fact]
    public async Task Without_a_credentials_file_S3_requests_are_signed_with_credentials_exchanged_for_the_web_identity_token()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        await using (var db = Db(database))
            await Corfedo.Features.Access.Setup.InstallationInitialization.EnsureAsync(db, TestContext.Current.CancellationToken);
        var token = Path.Combine(_directory, "web-identity-token");
        await File.WriteAllTextAsync(token, "service-account-token", TestContext.Current.CancellationToken);
        const string role = "arn:aws:iam::123456789012:role/corfedo-artifacts";
        var exchanges = new ConcurrentQueue<(string? Role, string? Token)>();
        var storageRequests = new ConcurrentQueue<(string Authorization, string SessionToken)>();
        // An empty builder reads no configuration, so the listener has this loopback endpoint and none that the machine's
        // environment configures.
        var builder = WebApplication.CreateEmptyBuilder(new());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        await using var aws = builder.Build();
        aws.Run(async context =>
        {
            if (context.Request.HasFormContentType && await context.Request.ReadFormAsync(context.RequestAborted) is var form
                && form["Action"] == "AssumeRoleWithWebIdentity")
            {
                exchanges.Enqueue((form["RoleArn"], form["WebIdentityToken"]));
                context.Response.ContentType = "text/xml";
                await context.Response.WriteAsync($"""
                    <AssumeRoleWithWebIdentityResponse xmlns="https://sts.amazonaws.com/doc/2011-06-15/">
                      <AssumeRoleWithWebIdentityResult>
                        <Credentials>
                          <AccessKeyId>ASIAEXCHANGEDKEY0001</AccessKeyId>
                          <SecretAccessKey>exchanged-secret</SecretAccessKey>
                          <SessionToken>exchanged-session-token</SessionToken>
                          <Expiration>{DateTime.UtcNow.AddHours(1):yyyy-MM-ddTHH:mm:ssZ}</Expiration>
                        </Credentials>
                      </AssumeRoleWithWebIdentityResult>
                      <ResponseMetadata><RequestId>{Guid.NewGuid():D}</RequestId></ResponseMetadata>
                    </AssumeRoleWithWebIdentityResponse>
                    """, context.RequestAborted);
                return;
            }
            storageRequests.Enqueue((context.Request.Headers.Authorization.ToString(), context.Request.Headers["x-amz-security-token"].ToString()));
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "application/xml";
            await context.Response.WriteAsync("<Error><Code>AccessDenied</Code><Message>Access Denied</Message></Error>", context.RequestAborted);
        });
        await aws.StartAsync(TestContext.Current.CancellationToken);
        var address = aws.ListenerAddress(Uri.UriSchemeHttp, IPAddress.Loopback.ToString()).ToString();

        var storage = new { Driver = "S3", S3 = new { Bucket = "corfedo-artifacts", Region = "us-east-1", ServiceUrl = address, ForcePathStyle = true } };
        var result = await RunAsync(database.ConnectionString, "configure",
            new { Storage = storage, Artifacts = new { MaximumBuildBytes = 1L << 30 }, Volume = "Unbounded", BudgetBytes = 64L << 30 },
            variables: new Dictionary<string, string>
            {
                ["AWS_WEB_IDENTITY_TOKEN_FILE"] = token, ["AWS_ROLE_ARN"] = role, ["AWS_ROLE_SESSION_NAME"] = "corfedo-test",
                ["AWS_REGION"] = "us-east-1", ["AWS_ENDPOINT_URL_STS"] = address, ["AWS_IGNORE_CONFIGURED_ENDPOINT_URLS"] = "false",
                ["AWS_EC2_METADATA_DISABLED"] = "true",
                // The child inherits the machine's environment. Credentials there would precede the web identity in the chain.
                ["AWS_ACCESS_KEY_ID"] = "", ["AWS_SECRET_ACCESS_KEY"] = "", ["AWS_SECRET_KEY"] = "", ["AWS_SESSION_TOKEN"] = "",
                // FIPS and dual-stack endpoints refuse an endpoint override, and a CA bundle that cannot be read fails every client.
                // The values here take precedence over the same settings of a profile in the machine's shared AWS files.
                ["AWS_USE_FIPS_ENDPOINT"] = "false", ["AWS_USE_DUALSTACK_ENDPOINT"] = "false", ["AWS_CA_BUNDLE"] = ""
            });

        Assert.True(exchanges.Count == 1 && !storageRequests.IsEmpty, result.Output);
        Assert.Equal((role, "service-account-token"), exchanges.Single());
        Assert.All(storageRequests, request =>
        {
            Assert.StartsWith("AWS4-HMAC-SHA256 Credential=ASIAEXCHANGEDKEY0001/", request.Authorization);
            Assert.Equal("exchanged-session-token", request.SessionToken);
        });
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Shared storage refused the request (403 AccessDenied)", result.Output);
    }
}
