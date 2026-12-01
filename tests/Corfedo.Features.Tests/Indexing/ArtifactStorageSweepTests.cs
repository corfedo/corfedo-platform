using Corfedo.Features.Indexing.Recovery;
using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Repositories;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Indexing.Storage;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Corfedo.Features.Engine;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Runtime.Persistence.Storage;
using Corfedo.Testing.Containers;
using Corfedo.Testing.Storage;

namespace Corfedo.Features.Tests.Indexing;

[Trait("Category", "Integration")]
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class ArtifactStorageSweepTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Attempt 1 uploads and fails; attempt 2 of the same build is accepted. The failed prefix is reclaimed while the
    // accepted attempt, the publication target, keeps its bytes and is charged its declared size.
    [Fact]
    public async Task Failed_attempts_are_reclaimed_while_the_accepted_attempt_of_the_same_build_is_kept()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        await using var control = await ControlAsync(forge);
        var (node, failed) = await FailFirstAttemptAsync(forge, control);
        var accepted = await AcceptNextAttemptAsync(forge, control, node);
        await AgeTerminalAttemptsAsync(forge);
        await SweepAsync(control);
        await using var db = forge.Identity.TenantDb();
        var attempts = await db.IndexBuildAttempts.OrderBy(x => x.AttemptNumber).ToArrayAsync(Ct);
        Assert.Equal((AttemptStorageState.Reclaimed, 0L), (attempts[0].StorageState, attempts[0].StorageChargeBytes));
        Assert.False(Directory.Exists(Prefix(control, attempts[0])));
        var declared = await db.IndexArtifacts.SumAsync(x => x.SizeBytes, Ct);
        Assert.Equal((IndexAttemptState.Accepted, AttemptStorageState.Retained, declared), (attempts[1].State, attempts[1].StorageState, attempts[1].StorageChargeBytes));
        Assert.True(File.Exists(control.Artifacts.Source(accepted.Manifest)));
        var capacity = await db.CompletionCapacities.SingleAsync(Ct);
        Assert.Equal((0, declared, 0L), (capacity.Outstanding, capacity.ChargeBytes, capacity.UnattributedBytes));
        Assert.Equal(CompletionDecision.FailureRecorded, (await CompleteAsync(control, failed)).Decision);
    }

    // A delayed writer adds bytes after reclamation. The next measurement charges them and returns the prefix to reclaiming;
    // the sweep deletes them again.
    [Fact]
    public async Task Late_bytes_under_a_reclaimed_prefix_are_charged_and_deleted_again()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        await using var control = await ControlAsync(forge);
        await FailFirstAttemptAsync(forge, control);
        await AgeTerminalAttemptsAsync(forge);
        await SweepAsync(control);
        IndexBuildAttempt attempt;
        await using (var db = forge.Identity.TenantDb()) attempt = await db.IndexBuildAttempts.SingleAsync(Ct);
        Assert.Equal(AttemptStorageState.Reclaimed, attempt.StorageState);
        var late = Path.Combine(Prefix(control, attempt), "late-shard");
        Directory.CreateDirectory(Path.GetDirectoryName(late)!); await File.WriteAllBytesAsync(late, new byte[4096], Ct);
        await control.Destination.InvokeSystemAsync(new RecordArtifactUsage {
            Usage = await EngineArtifactNamespace.MeasureAsync(control.Artifacts.Driver, Ct) }, cancellationToken: Ct);
        await using (var db = forge.Identity.TenantDb())
        {
            attempt = await db.IndexBuildAttempts.SingleAsync(Ct);
            Assert.Equal((AttemptStorageState.Reclaiming, 4096L), (attempt.StorageState, attempt.StorageChargeBytes));
            Assert.Equal(4096, (await db.CompletionCapacities.SingleAsync(Ct)).ChargeBytes);
        }
        await SweepAsync(control);
        Assert.False(File.Exists(late));
        await using (var db = forge.Identity.TenantDb())
        {
            attempt = await db.IndexBuildAttempts.SingleAsync(Ct);
            Assert.Equal((AttemptStorageState.Reclaimed, 0L), (attempt.StorageState, attempt.StorageChargeBytes));
            Assert.Equal(0, (await db.CompletionCapacities.SingleAsync(Ct)).ChargeBytes);
        }
    }

    // A superseded build stays protected while it is the retained build, also past RetainUntil, until reconciliation clears
    // the reference at the retention end; the next sweep then reclaims it while the serving build is kept.
    [Fact]
    public async Task A_retained_build_is_reclaimed_only_after_its_retention_reference_is_cleared()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        await using var control = await ControlAsync(forge);
        var (node, first) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, control);
        Assert.Equal(CompletionDecision.Received, (await CompleteAsync(control, first)).Decision);
        await control.ProcessCompletionsAsync(Ct);
        await using (var db = forge.Identity.TenantDb())
        {
            var repository = await db.Repositories.SingleAsync(Ct);
            await forge.Gateway(false).InvokeAsync(new RequestIndexBuildRequest { RepositoryId = repository.RepositoryId,
                ExpectedConfigurationRevision = 1, IdempotencyKey = Guid.NewGuid() }, forge.Identity.Authority, Ct);
        }
        var second = await AcceptNextAttemptAsync(forge, control, node);
        var retained = EngineGuid.FromBytes(first.Manifest.Content.Build.BuildId);
        var serving = EngineGuid.FromBytes(second.Manifest.Content.Build.BuildId);
        await using (var db = forge.Identity.SystemDb())
        {
            await db.DesiredPlacements.ExecuteDeleteAsync(Ct);
            await db.Database.ExecuteSqlAsync($"""
                UPDATE serving.repository_publications SET "TargetBuildId" = {serving}, "ServingBuildId" = {serving},
                  "ServingCommittedAt" = (SELECT "CommittedAt" FROM indexing.builds WHERE "BuildId" = {serving}),
                  "RetainedBuildId" = {retained}, "RetainUntil" = clock_timestamp() + interval '1 hour'
                """, Ct);
        }
        await AgeTerminalAttemptsAsync(forge);
        await SweepAsync(control);
        Assert.True(File.Exists(control.Artifacts.Source(first.Manifest)));
        await using (var db = forge.Identity.SystemDb())
            await db.Database.ExecuteSqlRawAsync("UPDATE serving.repository_publications SET \"RetainUntil\" = clock_timestamp() - interval '1 hour'", Ct);
        await SweepAsync(control);
        Assert.True(File.Exists(control.Artifacts.Source(first.Manifest)));
        await using (var db = forge.Identity.SystemDb())
            await db.Database.ExecuteSqlRawAsync("UPDATE serving.repository_publications SET \"RetainedBuildId\" = NULL, \"RetainUntil\" = NULL", Ct);
        await SweepAsync(control);
        Assert.False(File.Exists(control.Artifacts.Source(first.Manifest)));
        Assert.True(File.Exists(control.Artifacts.Source(second.Manifest)));
        await using (var db = forge.Identity.TenantDb())
        {
            var attempts = await db.IndexBuildAttempts.ToDictionaryAsync(x => x.BuildId, Ct);
            Assert.Equal((AttemptStorageState.Reclaimed, 0L), (attempts[retained].StorageState, attempts[retained].StorageChargeBytes));
            Assert.Equal(AttemptStorageState.Retained, attempts[serving].StorageState);
        }
    }

    // Bytes that belong to no attempt are charged when first seen and deleted only after the orphan grace period.
    [Fact]
    public async Task Orphans_are_charged_when_found_and_deleted_after_their_grace_period()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        await using var control = await ControlAsync(forge);
        var root = control.Artifacts.Root;
        var unknown = Path.Combine(root, "attempts", Guid.NewGuid().ToString("D"), "1", Guid.NewGuid().ToString("D"), "1", "n", "shard");
        var staging = Path.Combine(root, "attempts", ".corfedo-staging-orphan");
        // Files outside attempts/ do not belong to Control: they are neither charged nor deleted.
        var foreign = Path.Combine(root, "lost+found", "kept");
        Directory.CreateDirectory(Path.GetDirectoryName(unknown)!); Directory.CreateDirectory(Path.GetDirectoryName(foreign)!);
        await File.WriteAllBytesAsync(unknown, new byte[100], Ct); await File.WriteAllBytesAsync(staging, new byte[20], Ct);
        await File.WriteAllBytesAsync(foreign, new byte[50], Ct);
        await SweepAsync(control);
        await using (var db = forge.Identity.SystemDb())
        {
            Assert.Equal(2, await db.StorageOrphans.CountAsync(Ct));
            var capacity = await db.CompletionCapacities.SingleAsync(Ct);
            Assert.Equal((120L, 120L), (capacity.UnattributedBytes, capacity.ChargeBytes));
            await db.Database.ExecuteSqlRawAsync("UPDATE indexing.storage_orphans SET \"FirstObservedAt\" = clock_timestamp() - interval '2 hours'", Ct);
        }
        Assert.True(File.Exists(unknown) && File.Exists(staging));
        await SweepAsync(control);
        Assert.False(File.Exists(unknown) || File.Exists(staging));
        Assert.True(File.Exists(foreign));
        await using (var db = forge.Identity.SystemDb())
        {
            Assert.Empty(await db.StorageOrphans.ToArrayAsync(Ct));
            var capacity = await db.CompletionCapacities.SingleAsync(Ct);
            Assert.Equal((0L, 0L), (capacity.UnattributedBytes, capacity.ChargeBytes));
        }
    }

    // A configuration change closes admission until a sweep has measured the namespace under it.
    [Fact]
    public async Task Admission_opens_only_after_a_sweep_measures_the_configured_namespace()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        await using var control = await ControlAsync(forge);
        await forge.Gateway(false).InvokeAsync(await forge.CreateBuildRequestAsync(), forge.Identity.Authority, Ct);
        await using (var db = forge.Identity.SystemDb())
            await db.Database.ExecuteSqlRawAsync("UPDATE indexing.completion_capacity SET \"ConfiguredAt\" = clock_timestamp(), \"MeasuredAt\" = NULL", Ct);
        var node = EngineControlFixture.Registration(); await control.Client.RegisterNodeAsync(node, control.Headers(), cancellationToken: Ct);
        var request = new ClaimBuildsRequest { Node = node.Node, AvailableSlots = 1 };
        var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        Assert.Empty((await client.ClaimBuildsAsync(request, control.Headers(), cancellationToken: Ct)).Assignments);
        await SweepAsync(control);
        Assert.Single((await control.ClaimUntilAssignedAsync(request)).Assignments);
    }

    // Control starts before the installation's storage identity is active. Until then its sweep neither measures nor reclaims and no
    // build is reserved; once configuration activates the identity, the same process sweeps and admits builds.
    [Fact]
    public async Task Before_the_storage_identity_is_active_the_sweep_is_skipped_and_admission_is_closed()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        await using var control = await ControlAsync(forge);
        await forge.Gateway(false).InvokeAsync(await forge.CreateBuildRequestAsync(), forge.Identity.Authority, Ct);
        await using (var db = forge.Identity.SystemDb())
        {
            await db.Database.ExecuteSqlRawAsync("DELETE FROM system.shared_storage", Ct);
            await db.Database.ExecuteSqlRawAsync("UPDATE indexing.completion_capacity SET \"ConfiguredAt\" = clock_timestamp(), \"MeasuredAt\" = NULL", Ct);
        }
        Directory.CreateDirectory(Path.Combine(control.Artifacts.Root, "attempts"));
        await File.WriteAllBytesAsync(Path.Combine(control.Artifacts.Root, "attempts", "stray"), [1, 2, 3], Ct);
        var node = EngineControlFixture.Registration(); await control.Client.RegisterNodeAsync(node, control.Headers(), cancellationToken: Ct);
        var request = new ClaimBuildsRequest { Node = node.Node, AvailableSlots = 1 };
        var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        await SweepAsync(control);
        await using (var db = forge.Identity.SystemDb())
        {
            Assert.Null((await db.CompletionCapacities.SingleAsync(Ct)).MeasuredAt);
            Assert.False(await db.StorageOrphans.AnyAsync(Ct));
        }
        Assert.Empty((await client.ClaimBuildsAsync(request, control.Headers(), cancellationToken: Ct)).Assignments);
        var binding = control.Services.GetRequiredService<SharedStorageBinding>();
        Assert.Contains("not configured", (await Assert.ThrowsAsync<IOException>(() => binding.HeadAsync("attempts/stray", Ct))).Message);

        await using (var db = forge.Identity.SystemDb())
            await SharedStorageClaims.ActivateAsync(db, control.Artifacts.Settings.Storage, control.Artifacts.StorageIdentity, Ct);
        await SweepAsync(control);
        await using (var db = forge.Identity.SystemDb()) Assert.Equal(["attempts/stray"], await db.StorageOrphans.Select(x => x.Key).ToListAsync(Ct));
        Assert.Single((await control.ClaimUntilAssignedAsync(request)).Assignments);
    }

    // Repository deletion stops the publication target from protecting its accepted build at once; the build's placements
    // drain before its bytes are deleted.
    [Fact]
    public async Task Deleted_repository_builds_are_reclaimed_after_their_placements_drain()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        await using var control = await ControlAsync(forge);
        var (_, input) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, control);
        Assert.Equal(CompletionDecision.Received, (await CompleteAsync(control, input)).Decision);
        await control.ProcessCompletionsAsync(Ct);
        await AgeTerminalAttemptsAsync(forge);
        await SweepAsync(control);
        Assert.True(File.Exists(control.Artifacts.Source(input.Manifest)));
        long revision;
        await using (var db = forge.Identity.TenantDb()) revision = (await db.Repositories.SingleAsync(Ct)).Revision;
        await forge.Gateway(false).InvokeAsync(new DeleteRepositoryRequest { RepositoryId = (long)input.Manifest.Content.RepositoryId, ExpectedRevision = revision }, forge.Identity.Authority, Ct);
        await Eventual.UntilAsync(async () =>
        {
            await using var db = forge.Identity.SystemDb();
            return !await db.DesiredPlacements.AnyAsync(Ct);
        }, "placements of the deleted repository drain", TimeSpan.FromSeconds(30));
        await SweepAsync(control);
        Assert.False(File.Exists(control.Artifacts.Source(input.Manifest)));
        await using (var db = forge.Identity.TenantDb())
        {
            var attempt = await db.IndexBuildAttempts.SingleAsync(Ct);
            Assert.Equal((AttemptStorageState.Reclaimed, 0L), (attempt.StorageState, attempt.StorageChargeBytes));
        }
    }

    // On S3 the sweep measures and deletes through the bucket: the failed attempt's prefix is reclaimed and the accepted one kept.
    [Fact]
    public async Task On_S3_failed_attempt_output_is_reclaimed_and_accepted_output_kept()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        await using var control = await ControlAsync(forge);
        var (node, _) = await FailFirstAttemptAsync(forge, control);
        var accepted = await AcceptNextAttemptAsync(forge, control, node);
        await AgeTerminalAttemptsAsync(forge);
        var server = await S3TestServer.GetAsync();
        var options = await server.CreateBucketAsync(prefix: "installation");
        await server.MarkAsync(options, control.Artifacts.StorageIdentity);
        using var driver = S3StorageDriver.Create(options, control.Artifacts.StorageIdentity);
        await control.Artifacts.CopyToAsync(driver, Ct);
        var storage = new EngineArtifactStorage(control.Artifacts.Options, driver);
        await Sweeper(control, storage, NullLogger<ArtifactStorageSweeper>.Instance).SweepAsync(Ct);

        await using var db = forge.Identity.TenantDb();
        var attempts = await db.IndexBuildAttempts.OrderBy(x => x.AttemptNumber).ToArrayAsync(Ct);
        Assert.Equal((AttemptStorageState.Reclaimed, 0L), (attempts[0].StorageState, attempts[0].StorageChargeBytes));
        Assert.Empty(await driver.ListAsync(attempts[0].OutputKeyPrefix + "/", Ct).ToListAsync(Ct));
        Assert.NotNull(await driver.HeadAsync(accepted.Manifest.Location.Key, Ct));
        var declared = await db.IndexArtifacts.SumAsync(x => x.SizeBytes, Ct);
        Assert.Equal((AttemptStorageState.Retained, declared), (attempts[1].StorageState, attempts[1].StorageChargeBytes));
    }

    // A deletion that fails leaves the attempt reclaiming with its charge; the next sweep finishes it.
    [Fact]
    public async Task A_failed_deletion_keeps_the_charge_and_the_next_sweep_retries()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        await using var control = await ControlAsync(forge);
        await FailFirstAttemptAsync(forge, control);
        await AgeTerminalAttemptsAsync(forge);
        IndexBuildAttempt attempt;
        await using (var db = forge.Identity.TenantDb()) attempt = await db.IndexBuildAttempts.SingleAsync(Ct);
        var prefix = Prefix(control, attempt);
        var failing = new EngineArtifactStorage(control.Artifacts.Options, new FailingPrefixDeletes(control.Artifacts.Storage.Driver));
        await Sweeper(control, failing, NullLogger<ArtifactStorageSweeper>.Instance).SweepAsync(Ct);
        Assert.True(Directory.Exists(prefix));
        await using (var db = forge.Identity.TenantDb())
        {
            attempt = await db.IndexBuildAttempts.SingleAsync(Ct);
            Assert.Equal((AttemptStorageState.Reclaiming, control.Artifacts.Options.MaximumBuildBytes), (attempt.StorageState, attempt.StorageChargeBytes));
            Assert.Equal(control.Artifacts.Options.MaximumBuildBytes, (await db.CompletionCapacities.SingleAsync(Ct)).ChargeBytes);
        }
        await SweepAsync(control);
        await using (var db = forge.Identity.TenantDb())
        {
            attempt = await db.IndexBuildAttempts.SingleAsync(Ct);
            Assert.Equal((AttemptStorageState.Reclaimed, 0L), (attempt.StorageState, attempt.StorageChargeBytes));
        }
        Assert.False(Directory.Exists(prefix));
    }

    // On a shared volume the sweep compares free space with the budget not yet on disk plus headroom. A shortage is logged
    // when a sweep first finds it, not again while it lasts, and its end is logged once.
    [Fact]
    public async Task A_shared_volume_sweep_warns_once_when_free_space_does_not_cover_the_unused_budget()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        await using var control = await ControlAsync(forge);
        var available = control.Artifacts.Driver.Volume().AvailableBytes;
        async Task SetBudgetAsync(long budget)
        {
            await using var db = forge.Identity.SystemDb();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE indexing.completion_capacity SET \"Volume\" = {(int)ArtifactVolume.Shared}, \"HeadroomBytes\" = {1L << 20}, \"BudgetBytes\" = {budget}", Ct);
        }
        var logger = new SweepLogger();
        var sweeper = Sweeper(control, control.Artifacts.Storage, logger);
        await SetBudgetAsync(checked(available * 2));
        await sweeper.SweepAsync(Ct);
        await sweeper.SweepAsync(Ct);
        var warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("short of the unused budget plus headroom", warning.Message);
        await SetBudgetAsync(control.Artifacts.Options.MaximumBuildBytes);
        await sweeper.SweepAsync(Ct);
        await sweeper.SweepAsync(Ct);
        Assert.Equal([LogLevel.Warning, LogLevel.Information], logger.Entries.Select(x => x.Level));
    }

    // The test's driver, except that deleting a prefix fails as a permission error on disk does.
    private sealed class FailingPrefixDeletes(IStorageDriver driver) : IStorageDriver
    {
        public Task VerifyAsync(CancellationToken cancellationToken) => driver.VerifyAsync(cancellationToken);
        public StorageVolume? Volume() => driver.Volume();
        public Task PutAsync(string key, Stream content, ReadOnlyMemory<byte> sha256, CancellationToken cancellationToken) =>
            driver.PutAsync(key, content, sha256, cancellationToken);
        public Task<StoredObject?> HeadAsync(string key, CancellationToken cancellationToken) => driver.HeadAsync(key, cancellationToken);
        public Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken) => driver.OpenReadAsync(key, cancellationToken);
        public IAsyncEnumerable<StoredObject> ListAsync(string prefix, CancellationToken cancellationToken) => driver.ListAsync(prefix, cancellationToken);
        public Task DeleteAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken) => driver.DeleteAsync(keys, cancellationToken);
        public Task DeletePrefixAsync(string prefix, CancellationToken cancellationToken) =>
            throw new UnauthorizedAccessException($"Access to the path '{prefix}' is denied.");
        // The test's driver belongs to the fixture.
        public void Dispose() { }
    }

    private sealed class SweepLogger : ILogger<ArtifactStorageSweeper>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private static Task<EngineControlFixture> ControlAsync(ForgeTestFixture forge) => EngineControlFixture.CreateAsync(TestOperations.Operations,
        identity: forge.Identity, configure: forge.ConfigureControl, files: forge.ControlFiles, runtime: forge.RuntimeConnectionString);

    private static Task SweepAsync(EngineControlFixture control) =>
        Sweeper(control, control.Artifacts.Storage, NullLogger<ArtifactStorageSweeper>.Instance).SweepAsync(Ct);

    // A sweeper over the test's storage, gated on the Control process's binding to the installation's storage identity.
    private static ArtifactStorageSweeper Sweeper(EngineControlFixture control, EngineArtifactStorage storage, ILogger<ArtifactStorageSweeper> logger) =>
        new(control.Destination, storage, control.Services.GetRequiredService<SharedStorageBinding>(), logger);

    private static async Task<CompleteBuildResponse> CompleteAsync(EngineControlFixture control, CompleteBuildRequest input) =>
        await new BuildCoordinator.BuildCoordinatorClient(control.Channel).CompleteBuildAsync(input, control.Headers(), cancellationToken: Ct);

    private static string Prefix(EngineControlFixture control, IndexBuildAttempt attempt) => Path.Combine(control.Artifacts.Root, attempt.OutputKeyPrefix);

    // The first attempt wrote its full output before the worker reported an extraction failure.
    private static async Task<(RegisterNodeRequest Node, CompleteBuildRequest Input)> FailFirstAttemptAsync(ForgeTestFixture forge, EngineControlFixture control)
    {
        var (node, input) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, control);
        input.Failure = new() { Kind = BuildFailureKind.Extraction };
        Assert.Equal(CompletionDecision.Received, (await CompleteAsync(control, input)).Decision);
        await control.ProcessCompletionsAsync(Ct);
        Assert.Equal(CompletionDecision.FailureRecorded, (await CompleteAsync(control, input)).Decision);
        return (node, input);
    }

    private static async Task<CompleteBuildRequest> AcceptNextAttemptAsync(ForgeTestFixture forge, EngineControlFixture control, RegisterNodeRequest node)
    {
        await BuildLeaseRecords.DueAsync(control, Ct);
        await control.Client.HeartbeatAsync(new() { Node = node.Node, Sequence = 1 }, control.Headers(), cancellationToken: Ct);
        var assignment = Assert.Single((await control.ClaimUntilAssignedAsync(new() { Node = node.Node, AvailableSlots = 1 })).Assignments);
        var files = control.Artifacts; files.Content = assignment.Content.Clone(); files.Prefix = assignment.OutputKeyPrefix;
        var input = new CompleteBuildRequest { CompletionId = EngineGuid.ToBytes(Guid.NewGuid()),
            Authority = new() { Node = node.Node.Clone(), Build = assignment.Content.Build },
            Manifest = files.Manifest(files.Shards().Concat([files.Write(ArtifactKind.Dependencies)]), datasets: true) };
        Assert.Equal(CompletionDecision.Received, (await CompleteAsync(control, input)).Decision);
        await control.ProcessCompletionsAsync(Ct);
        Assert.Equal(CompletionDecision.AlreadyAccepted, (await CompleteAsync(control, input)).Decision);
        return input;
    }

    // Moves completions past the reclamation grace period in database history.
    private static async Task AgeTerminalAttemptsAsync(ForgeTestFixture forge)
    {
        await using var db = forge.Identity.TenantDb();
        await db.Database.ExecuteSqlRawAsync("UPDATE indexing.build_attempts SET \"CompletedAt\" = \"CompletedAt\" - interval '1 hour' WHERE \"CompletedAt\" IS NOT NULL", Ct);
    }
}
