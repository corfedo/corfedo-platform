using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Engine;
using Corfedo.Testing.Processes;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Corfedo.Features.Indexing.Claims;

namespace Corfedo.Features.Tests.Indexing.Claims;

/// <summary>The build lease on Corfedo Work: due times, takeover and fencing of an earlier holder, and busy settlement.</summary>
[Trait("Category", "Integration")]
public sealed class BuildLeaseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static Task<EngineControlFixture> ControlAsync(ForgeTestFixture forge) => EngineControlFixture.CreateAsync(TestOperations.Operations,
        identity: forge.Identity, configure: forge.ConfigureControl, runtime: forge.RuntimeConnectionString, files: forge.ControlFiles);
    private static ClaimBuildsRequest Claim(RegisterNodeRequest registration) =>
        new() { Node = registration.Node, AvailableSlots = registration.Indexer.Slots };
    private static AttemptAuthority Authority(RegisterNodeRequest registration, Corfedo.Engine.Protocol.V1.BuildAssignment assignment) =>
        new() { Node = registration.Node, Build = assignment.Content.Build };

    private static async Task<(RegisterNodeRequest Registration, Corfedo.Engine.Protocol.V1.BuildAssignment Assignment)> AssignAsync(ForgeTestFixture forge,
        EngineControlFixture control)
    {
        await forge.Gateway(false).InvokeAsync(await forge.CreateBuildRequestAsync(), forge.Identity.Authority, Ct);
        var registration = EngineControlFixture.Registration();
        await control.Client.RegisterNodeAsync(registration, control.Headers(), cancellationToken: Ct);
        var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        return (registration, Assert.Single((await client.ClaimBuildsAsync(Claim(registration), control.Headers(), cancellationToken: Ct)).Assignments));
    }

    [Fact]
    public async Task A_requested_build_is_due_and_a_settled_expiry_makes_it_due_again()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await ControlAsync(forge);
        await forge.Gateway(false).InvokeAsync(await forge.CreateBuildRequestAsync(), forge.Identity.Authority, Ct);
        await using (var db = forge.Identity.TenantDb())
        {
            var requested = await db.IndexBuilds.SingleAsync(Ct);
            Assert.Equal((IndexBuildState.Pending, 0L), (requested.State, requested.CurrentAttemptNumber));
        }
        var due = await BuildLeaseRecords.ReadAsync(control, Ct);
        Assert.Null(due.ExpiresAt); Assert.True(due.DueAt <= due.ReadAt);
        var registration = EngineControlFixture.Registration();
        await control.Client.RegisterNodeAsync(registration, control.Headers(), cancellationToken: Ct);
        Assert.Single((await new BuildCoordinator.BuildCoordinatorClient(control.Channel).ClaimBuildsAsync(Claim(registration), control.Headers(), cancellationToken: Ct)).Assignments);
        await using (var db = forge.Identity.TenantDb())
        {
            var running = await db.IndexBuilds.SingleAsync(Ct);
            Assert.Equal((IndexBuildState.Running, 1L), (running.State, running.CurrentAttemptNumber));
        }
        var held = await BuildLeaseRecords.ReadAsync(control, Ct);
        Assert.Equal((new OwnerId(EngineGuid.FromBytes(registration.Node.Incarnation)), 1L), (held.Owner, held.Epoch));
        Assert.True(held.ExpiresAt > held.ReadAt);
        await BuildLeaseRecords.ExpireAsync(control, Ct);
        await using (var db = forge.Identity.TenantDb())
        {
            Assert.Equal(IndexBuildState.Pending, (await db.IndexBuilds.SingleAsync(Ct)).State);
            Assert.Equal(IndexAttemptState.Expired, (await db.IndexBuildAttempts.SingleAsync(Ct)).State);
        }
        var settled = await BuildLeaseRecords.ReadAsync(control, Ct);
        Assert.True(settled.DueAt <= settled.ReadAt);
    }

    // An indexer that restarted takes the build over after its predecessor's lease expired and settled. The predecessor's renewals, progress and
    // completion are fenced, and its lease, of an earlier epoch and another owner, no longer guards anything.
    [Fact]
    public async Task A_takeover_fences_the_earlier_holder()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await ControlAsync(forge);
        var (earlier, first) = await AssignAsync(forge, control);
        await BuildLeaseRecords.ExpireAsync(control, Ct);
        var later = earlier.Clone(); later.Node.Incarnation = EngineGuid.ToBytes(Guid.NewGuid());
        await control.Client.RegisterNodeAsync(later, control.Headers(), cancellationToken: Ct);
        var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        var second = Assert.Single((await client.ClaimBuildsAsync(Claim(later), control.Headers(), cancellationToken: Ct)).Assignments);
        Assert.Equal(2U, second.Content.Build.Attempt);
        var buildId = EngineGuid.FromBytes(second.Content.Build.BuildId);
        var taken = await BuildLeaseRecords.ReadAsync(control, buildId, Ct);
        Assert.Equal((new OwnerId(EngineGuid.FromBytes(later.Node.Incarnation)), 2L, 1), (taken.Owner, taken.Epoch, taken.Takeovers));
        Assert.Equal(LeaseDecision.Fenced, (await client.RenewBuildLeaseAsync(new() { Authority = Authority(earlier, first) }, control.Headers(), cancellationToken: Ct)).Decision);
        Assert.Equal(LeaseDecision.Fenced, (await client.ReportBuildProgressAsync(new() { Authority = Authority(earlier, first), Sequence = 1,
            Progress = new() { Phase = BuildPhase.Fetching } }, control.Headers(), cancellationToken: Ct)).Decision);
        Assert.Equal(CompletionDecision.Fenced, (await client.CompleteBuildAsync(new() { CompletionId = EngineGuid.ToBytes(Guid.NewGuid()),
            Authority = Authority(earlier, first), Failure = new() { Kind = BuildFailureKind.Fetch } }, control.Headers(), cancellationToken: Ct)).Decision);
        Assert.Equal(LeaseDecision.Accepted, (await client.RenewBuildLeaseAsync(new() { Authority = Authority(later, second) }, control.Headers(), cancellationToken: Ct)).Decision);
        var leases = control.Services.GetRequiredService<BuildClaimLeases>();
        await using (var db = forge.Identity.TenantDb())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(Ct);
            Assert.False(await leases.GuardAsync(db, leases.Lease(buildId, EngineGuid.FromBytes(earlier.Node.Incarnation), 1), Ct));
            Assert.False(await leases.GuardAsync(db, leases.Lease(buildId, EngineGuid.FromBytes(later.Node.Incarnation), 1), Ct));
            Assert.True(await leases.GuardAsync(db, leases.Lease(buildId, EngineGuid.FromBytes(later.Node.Incarnation), 2), Ct));
            await transaction.RollbackAsync(Ct);
        }
    }

    // Settlement takes the tenant and repository rows, which the platform locks before the build, without waiting. While another transaction
    // holds either, the expired lease stays unsettled and counts no settlement failure; once it is released, the next pass settles it.
    [Theory]
    [InlineData("tenant")] [InlineData("repository")]
    public async Task Settlement_is_busy_while_the_tenant_or_repository_is_locked(string held)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); var busy = new BusySettlements();
        await using var control = await EngineControlFixture.CreateAsync(TestOperations.Operations, identity: forge.Identity, runtime: forge.RuntimeConnectionString,
            files: forge.ControlFiles, configure: builder =>
            {
                forge.ConfigureControl(builder);
                builder.Logging.AddProvider(busy).AddFilter<BusySettlements>(null, LogLevel.Debug);
            });
        await AssignAsync(forge, control);
        await using var blocker = forge.Identity.TenantDb(); await using var transaction = await blocker.Database.BeginTransactionAsync(Ct);
        if (held == "tenant")
            await blocker.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM identity.tenant_access WHERE \"TenantId\" = {forge.Identity.Tenant} FOR UPDATE", Ct);
        else await blocker.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM catalog.repositories WHERE \"TenantId\" = {forge.Identity.Tenant} FOR UPDATE", Ct);
        await BuildLeaseRecords.ExpireLeasesAsync(control, Ct);
        // Expiry passes find the lease while the row is held: the first at once, then a retry.
        await Eventual.UntilAsync(() => Task.FromResult(busy.Count >= 2), "settlement passes that find the row locked", TimeSpan.FromSeconds(15));
        await using (var db = forge.Identity.TenantDb())
        {
            Assert.Equal(IndexAttemptState.Running, (await db.IndexBuildAttempts.AsNoTracking().SingleAsync(Ct)).State);
            // Corfedo Work's lease reads carry no settlement state.
            var build = await db.IndexBuilds.IgnoreQueryFilters().SingleAsync(Ct);
            Assert.Equal(0L, db.Entry(build).Property<long>("SettledEpoch").CurrentValue);
            Assert.Equal(0, db.Entry(build).Property<int>("SettleFailures").CurrentValue);
        }
        await transaction.RollbackAsync(Ct);
        await BuildLeaseRecords.SettledAsync(forge.Identity);
        await using var check = forge.Identity.TenantDb();
        Assert.Equal(IndexAttemptState.Expired, (await check.IndexBuildAttempts.SingleAsync(Ct)).State);
        Assert.Equal(IndexBuildState.Pending, (await check.IndexBuilds.SingleAsync(Ct)).State);
    }

    // Counts Corfedo Work's reports of a settlement or claim callback that found a row locked.
    private sealed class BusySettlements : ILoggerProvider
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);
        public ILogger CreateLogger(string categoryName) => new Logger(this);
        public void Dispose() { }

        private sealed class Logger(BusySettlements log) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (eventId.Name == "lease.callback_busy") Interlocked.Increment(ref log._count);
            }
        }
    }
}
