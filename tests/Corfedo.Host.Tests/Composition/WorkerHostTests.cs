using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Corfedo.Data.DesignTime;
using Corfedo.Intelligence.Advisories;
using Corfedo.Intelligence.Dependencies;
using Corfedo.Intelligence.Vulnerabilities;
using Corfedo.Intelligence.Weaknesses;
using Corfedo.Features.Indexing.CachePurges;
using Corfedo.Features.Maintenance;
using Corfedo.Features.Sources.Sync;
using Corfedo.Testing.Containers;
using Corfedo.Testing.Execution;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Corfedo.Testing.Storage;
using Corfedo.Work;
using Corfedo.Intelligence.Dependencies.Projection;
using Corfedo.Intelligence.Dependencies.Packages;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Host.Tests.Composition;

[Trait("Category", "Integration")]
public sealed class WorkerHostTests
{
    public sealed record UnservedArgs;

    [Fact]
    public async Task The_worker_role_runs_the_job_catalogue_and_reports_due_jobs_that_no_process_serves()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var unserved = JobDefinition.Create<UnservedArgs>("test.unserved");
        // Due longer ago than Corfedo Work's grace, so monitoring opens its unserved incident at once.
        await using (var jobs = await TestJobs.StartAsync(database.ConnectionString, unserved))
            await jobs.Operations.RequestAsync(unserved, new UnservedArgs(), Schedule.At(DateTimeOffset.UtcNow.AddMinutes(-10)), cancellationToken: ct);
        using var artifacts = new EngineArtifactFixture();
        // Forge synchronization decrypts connection credentials, so the worker loads the product secret keys.
        var secrets = Directory.CreateDirectory(Path.Combine(artifacts.Root, "secrets")).FullName;
        File.WriteAllBytes(Path.Combine(secrets, "host-v1.key"), RandomNumberGenerator.GetBytes(32));
        File.WriteAllText(Path.Combine(secrets, "active-key"), "host-v1\n");
        await using var host = HostProcess.Start(["serve", "--profile", "worker"], new Dictionary<string, string>
        {
            // The Worker's jobs need only the Runtime grant set.
            ["CORFEDO_ConnectionStrings__Corfedo"] = await database.CreateRuntimeConnectionAsync(),
            ["CORFEDO_Secrets__KeyDirectory"] = secrets,
            ["CORFEDO_Storage__Disk__Root"] = artifacts.Root,
            // Tests use no live network; with synchronization off the OSV dispatcher requests no feed and the CWE import
            // downloads nothing.
            ["CORFEDO_Intelligence__Advisories__Enabled"] = "false", ["CORFEDO_Intelligence__Weaknesses__Enabled"] = "false"
        });
        using var client = new HttpClient { BaseAddress = await host.ListeningAsync(TimeSpan.FromSeconds(60)) };

        // The periodic jobs ran once in the real catalogue and their recurrences wait for the next interval.
        string[] periodic = [DependencyProjection.ReconciliationDefinition.Key, PackageDirectoryRollup.ReconciliationDefinition.Key,
            SecurityOverviewReadModel.ReconciliationDefinition.Key,
            DependencyCleanup.Definition.Key, VulnerabilityAnalysis.ReconciliationDefinition.Key, AdvisorySync.Definition.Key, WeaknessSync.Definition.Key,
            SearchHistoryRetention.Definition.Key, IntegrationDeliveryRetention.Definition.Key, IntegrationLinkExpiry.Definition.Key, AuditRetention.Definition.Key,
            CachePurgeRetention.Definition.Key];
        await Eventual.UntilAsync(async () =>
        {
            await using var db = Db(database);
            return await db.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM work.job_recurrences r
                WHERE r.definition = ANY({periodic}) AND r.next_at > clock_timestamp() + interval '9 minutes'
                    AND EXISTS (SELECT 1 FROM work.jobs j WHERE j.recurrence_id = r.id AND j.outcome = {(short)JobOutcome.Completed})
                """).SingleAsync(ct) == periodic.Length;
        }, "the periodic runs", TimeSpan.FromSeconds(30));
        await using (var db = Db(database))
        {
            // The live process runs every definition of the catalogue, the intelligence subscriptions and Corfedo Work's retention.
            Assert.Equal(new[] { DependencyProjection.Definition.Key, DependencyProjection.ReconciliationDefinition.Key, PackageDirectoryRollup.Definition.Key,
                PackageDirectoryRollup.ReconciliationDefinition.Key, PackageDirectoryRollup.RebuildDefinition.Key, SecurityOverviewReadModel.Definition.Key,
                SecurityOverviewReadModel.RebuildDefinition.Key, SecurityOverviewReadModel.ReconciliationDefinition.Key, DependencyCleanup.Definition.Key,
                DependencyCleanup.TenantDefinition.Key, VulnerabilityAnalysis.Definition.Key, VulnerabilityAnalysis.FanOutDefinition.Key,
                VulnerabilityAnalysis.ReconciliationDefinition.Key, UpgradeEvaluationJob.Definition.Key, AdvisorySync.Definition.Key, AdvisorySync.FeedDefinition.Key,
                WeaknessSync.Definition.Key, SearchHistoryRetention.Definition.Key, IntegrationDeliveryRetention.Definition.Key, IntegrationLinkExpiry.Definition.Key,
                AuditRetention.Definition.Key, ForgeSync.DispatchDefinition.Key, ForgeSync.Definition.Key, CachePurgeRetention.Definition.Key,
                WorkRetention.Definition.Key, IntelligenceSubscriptions.BuildAccepted.Key, IntelligenceSubscriptions.BuildPublished.Key,
                IntelligenceSubscriptions.DeletionRequested.Key }.Order(StringComparer.Ordinal), (await db.Database.SqlQuery<string>($"""
                SELECT d.definition AS "Value" FROM work.process_definitions d JOIN work.processes p ON p.owner = d.owner
                WHERE p.stopped_at IS NULL AND d.runs
                """).ToArrayAsync(ct)).Order(StringComparer.Ordinal));
            // Every definition records its attempts: each periodic run is in the run history.
            Assert.Equal(periodic.Length, await db.Database.SqlQuery<int>(
                $"""SELECT count(DISTINCT definition)::int AS "Value" FROM work.job_runs WHERE definition = ANY({periodic})""").SingleAsync(ct));
            // The operator opt-out reaches the dispatcher: every feed is recorded disabled and none is requested.
            Assert.Equal(12, await db.AdvisoryFeeds.CountAsync(x => !x.Enabled, ct));
            Assert.Equal(0, await db.Database.SqlQuery<int>(
                $"""SELECT count(*)::int AS "Value" FROM work.jobs WHERE definition = {AdvisorySync.FeedDefinition.Key}""").SingleAsync(ct));
        }
        await Eventual.UntilAsync(async () =>
        {
            using var ready = await client.GetAsync("/health/ready", ct);
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
            using var body = JsonDocument.Parse(await ready.Content.ReadAsStringAsync(ct));
            return body.RootElement.GetProperty("unservedJobs").EnumerateArray().Select(x => x.GetString()).SequenceEqual([unserved.Key])
                && body.RootElement.GetProperty("failedEvents").GetInt64() == 0;
        }, "readiness to list the unserved job and count failed events", TimeSpan.FromSeconds(45));
        // The incident handler logs the opening once.
        await Eventual.UntilAsync(() => Task.FromResult(host.Output.Contains($"Work incident Unserved opened for {unserved.Key}", StringComparison.Ordinal)),
            "the incident log", TimeSpan.FromSeconds(30));
    }

    // The worker has no hosting settings, so it trusts no proxy and every request reaches it directly.
    [Fact]
    public async Task A_role_without_hosting_settings_answers_health_requests_that_carry_forwarding_headers()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        using var artifacts = new EngineArtifactFixture();
        var secrets = Directory.CreateDirectory(Path.Combine(artifacts.Root, "secrets")).FullName;
        File.WriteAllBytes(Path.Combine(secrets, "host-v1.key"), RandomNumberGenerator.GetBytes(32));
        File.WriteAllText(Path.Combine(secrets, "active-key"), "host-v1\n");
        await using var host = HostProcess.Start(["serve", "--profile", "worker"], new Dictionary<string, string>
        {
            ["CORFEDO_ConnectionStrings__Corfedo"] = await database.CreateRuntimeConnectionAsync(),
            ["CORFEDO_Secrets__KeyDirectory"] = secrets,
            ["CORFEDO_Storage__Disk__Root"] = artifacts.Root,
            ["CORFEDO_Intelligence__Advisories__Enabled"] = "false", ["CORFEDO_Intelligence__Weaknesses__Enabled"] = "false"
        });
        using var client = new HttpClient { BaseAddress = await host.ListeningAsync(TimeSpan.FromSeconds(60)) };
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.9");
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        using var live = await client.GetAsync("/health/live", ct);
        Assert.Equal((HttpStatusCode.OK, """{"status":"live"}"""), (live.StatusCode, await live.Content.ReadAsStringAsync(ct)));
        using var ready = await client.GetAsync("/health/ready", ct);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        using var body = JsonDocument.Parse(await ready.Content.ReadAsStringAsync(ct));
        Assert.Equal(("ready", "worker"), (body.RootElement.GetProperty("status").GetString(), body.RootElement.GetProperty("profile").GetString()));
    }

    // A process starts before storage configuration. Once the installation's storage identity is active, a process on S3 checks the
    // bucket's identity marker at startup: it refuses a bucket without the marker and starts once the bucket holds it.
    [Fact]
    public async Task A_worker_on_S3_starts_before_configuration_and_then_only_on_a_bucket_marked_with_the_active_identity()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var server = await S3TestServer.GetAsync();
        var options = await server.CreateBucketAsync(prefix: "installation");
        var secrets = Directory.CreateTempSubdirectory("corfedo-worker-s3-").FullName;
        try
        {
            File.WriteAllBytes(Path.Combine(secrets, "host-v1.key"), RandomNumberGenerator.GetBytes(32));
            File.WriteAllText(Path.Combine(secrets, "active-key"), "host-v1\n");
            var environment = new Dictionary<string, string>
            {
                ["CORFEDO_ConnectionStrings__Corfedo"] = await database.CreateRuntimeConnectionAsync(), ["CORFEDO_Secrets__KeyDirectory"] = secrets,
                ["CORFEDO_Intelligence__Advisories__Enabled"] = "false", ["CORFEDO_Intelligence__Weaknesses__Enabled"] = "false"
            };
            foreach (var (key, value) in S3TestServer.Values(options)) environment["CORFEDO_" + key.Replace(":", "__", StringComparison.Ordinal)] = value!;
            await using (var unconfigured = HostProcess.Start(["serve", "--profile", "worker"], environment))
            {
                await unconfigured.ListeningAsync(TimeSpan.FromSeconds(60));
                await Eventual.UntilAsync(() => Task.FromResult(unconfigured.Output.Contains("Shared storage is not configured", StringComparison.Ordinal)),
                    "the unconfigured storage log", TimeSpan.FromSeconds(10));
            }
            var identity = Guid.NewGuid();
            await using (var db = Db(database)) await SharedStorageClaims.ActivateAsync(db, options, identity, TestContext.Current.CancellationToken);
            await using (var refused = HostProcess.Start(["serve", "--profile", "worker"], environment))
            {
                await refused.Exited.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
                Assert.NotEqual(0, refused.ExitCode);
                Assert.Contains("Storage root identity is unavailable", refused.Output);
            }
            await server.MarkAsync(options, identity);
            await using var host = HostProcess.Start(["serve", "--profile", "worker"], environment);
            await host.ListeningAsync(TimeSpan.FromSeconds(60));
        }
        finally { Directory.Delete(secrets, recursive: true); }
    }

    private static Corfedo.Data.Context.CorfedoDbContext Db(PostgresDatabase database) =>
        new(ProductDatabaseOptions.Create(database.ConnectionString), new() { Kind = Corfedo.Data.Execution.DatabaseAccessKind.System });
}
