using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using System.Text.Json;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Microsoft.EntityFrameworkCore;
using Corfedo.Features.Indexing.Artifacts;

namespace Corfedo.Features.Tests.Indexing;

[Trait("Category", "Integration")]
public sealed class CompletionProcessTests
{
    // Let one validator lose its claim through a pause or database disconnect. A successor must accept once and every stale mutation must fail.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Two_real_Control_processes_fence_a_paused_or_disconnected_validator_after_natural_claim_expiry(bool disconnect)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        await using var control = await EngineControlFixture.CreateAsync(TestOperations.Operations, identity: forge.Identity, configure: forge.ConfigureControl, files: forge.ControlFiles, connection: forge.ObservedConnectionString);
        var (_, completion) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, control);
        var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        Assert.Equal(CompletionDecision.Received, (await client.CompleteBuildAsync(completion, control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Decision);
        var barriers = Path.Combine(control.Artifacts.Root, "control-processes"); Directory.CreateDirectory(barriers);
        await using var network = new PostgresTcpFault(await forge.Identity.Database.CreateRuntimeConnectionAsync());
        var stale = StartAsync(forge, control, barriers, disconnect ? "database-loss" : "stale-owner", network.ConnectionString, indexing: ShortValidationLease.Options);
        try
        {
            await Eventual.UntilAsync(() => Task.FromResult(File.Exists(Path.Combine(barriers, "validated"))), "first process validated pins", TimeSpan.FromSeconds(25));
            if (disconnect)
            {
                network.Cut(); await File.WriteAllTextAsync(Path.Combine(barriers, "disconnected"), "only first Control's PostgreSQL sockets cut", TestContext.Current.CancellationToken);
                await Eventual.UntilAsync(() => Task.FromResult(File.Exists(Path.Combine(barriers, "database-loss-observed"))),
                    "disconnected process cannot renew or accept", TimeSpan.FromSeconds(15));
                Assert.Equal(CompletionDecision.Received, (await client.CompleteBuildAsync(completion, control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Decision);
            }
            await Eventual.UntilAsync(async () =>
            {
                var lease = await ValidationClaims.ReadAsync(control);
                return lease.ExpiresAt <= lease.ReadAt;
            }, "natural Control claim expiry", TimeSpan.FromSeconds(35));
            var successor = await StartAsync(forge, control, barriers, "recover", indexing: ShortValidationLease.Options);
            Assert.True(successor.ExitCode == 0, successor.Output);
            var oldClaim = JsonSerializer.Deserialize<ProbeLease>(await File.ReadAllTextAsync(Path.Combine(barriers, "validated"), TestContext.Current.CancellationToken))!;
            var newClaim = JsonSerializer.Deserialize<ProbeLease>(await File.ReadAllTextAsync(Path.Combine(barriers, "recovered"), TestContext.Current.CancellationToken))!;
            Assert.NotEqual(oldClaim.Owner, newClaim.Owner); Assert.Equal(oldClaim.Epoch + 1, newClaim.Epoch);
            network.Restore(); await File.WriteAllTextAsync(Path.Combine(barriers, "resume"), "resume", TestContext.Current.CancellationToken);
            var old = await stale; Assert.True(old.ExitCode == 0, old.Output);
            await AssertAcceptedOnceAsync(forge);
        }
        finally
        {
            network.Restore(); await File.WriteAllTextAsync(Path.Combine(barriers, "resume"), "finish bounded child", TestContext.Current.CancellationToken);
            var result = await stale; Assert.True(result.ExitCode == 0, result.Output);
        }
    }

    [Fact]
    public async Task Process_exit_after_validation_and_final_SQL_rolls_back_capacity_and_recovers()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        await using var control = await EngineControlFixture.CreateAsync(TestOperations.Operations, identity: forge.Identity, configure: forge.ConfigureControl, files: forge.ControlFiles, connection: forge.ObservedConnectionString);
        var (_, completion) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, control);
        var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        Assert.Equal(CompletionDecision.Received, (await client.CompleteBuildAsync(completion, control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Decision);
        var barriers = Path.Combine(control.Artifacts.Root, "control-crash"); Directory.CreateDirectory(barriers);
        var crash = await StartAsync(forge, control, barriers, "crash-before-final-commit");
        Assert.True(crash.ExitCode == 74, crash.Output);
        await using (var db = forge.Identity.TenantDb())
        {
            Assert.Equal(IndexAttemptState.Completing, (await db.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
            Assert.Empty(await db.IndexArtifacts.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(1, (await db.CompletionCapacities.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Outstanding);
            Assert.Empty(await db.AuditEvents.Where(x => x.Action == "indexing.build.accepted").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
        // This case ages the validation lease past its expiry after the hard process exit; the other test waits naturally.
        await ValidationClaims.ExpireAsync(control, TestContext.Current.CancellationToken);
        var recovered = await StartAsync(forge, control, barriers, "recover");
        Assert.True(recovered.ExitCode == 0, recovered.Output);
        await AssertAcceptedOnceAsync(forge);
        Assert.Equal(CompletionDecision.AlreadyAccepted, (await client.CompleteBuildAsync(completion, control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Decision);
    }

    private static async Task<TestProcessResult> StartAsync(ForgeTestFixture forge, EngineControlFixture control, string directory, string mode, string? connection = null,
        EngineIndexingOptions? indexing = null) =>
        await TestProcess.RunAsync("dotnet", [typeof(CompletionProcessTests).Assembly.Location, "probe-completion-process"],
            new Dictionary<string, string> { ["CORFEDO_CRASH_TEST_POSTGRES"] = connection ?? await forge.Identity.Database.CreateRuntimeConnectionAsync() },
            JsonSerializer.Serialize(new CompletionProcessInput { Mode = mode, BarrierDirectory = directory, Storage = control.Artifacts.Settings,
                Indexing = indexing ?? new() }), TimeSpan.FromSeconds(100));

    private static async Task AssertAcceptedOnceAsync(ForgeTestFixture forge)
    {
        await using var db = forge.Identity.TenantDb();
        Assert.Equal(IndexAttemptState.Accepted, (await db.IndexBuildAttempts.SingleAsync()).State);
        Assert.Equal(5, await db.IndexArtifacts.CountAsync());
        Assert.Equal(0, (await db.CompletionCapacities.SingleAsync()).Outstanding);
        Assert.Single(await db.AuditEvents.Where(x => x.Action == "indexing.build.accepted").ToArrayAsync());
    }
}
