using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Microsoft.EntityFrameworkCore;
using Corfedo.Features.Indexing.Claims;

namespace Corfedo.Features.Tests.Indexing.Claims;

// Attempt numbers fence every reservation; the attempt limit counts each attempt once, and rate limits not at all.
[Collection("Indexing admission")]
[Trait("Category", "Integration")]
public sealed class BuildAttemptLimitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static Task<EngineControlFixture> ControlAsync(ForgeTestFixture forge) => EngineControlFixture.CreateAsync(TestOperations.Operations,
        identity: forge.Identity, configure: forge.ConfigureControl, files: forge.ControlFiles, connection: forge.ObservedConnectionString);
    private static ClaimBuildsRequest Claim(RegisterNodeRequest node) => new() { Node = node.Node, AvailableSlots = node.Indexer.Slots };

    // Requests a build and registers an indexer for it.
    private static async Task<(RegisterNodeRequest Node, BuildCandidate Candidate)> StartAsync(ForgeTestFixture forge, EngineControlFixture control)
    {
        var request = await forge.CreateBuildRequestAsync();
        var build = (await forge.Gateway(false).InvokeAsync(request, forge.Identity.Authority, Ct)).Build;
        var node = EngineControlFixture.Registration();
        await control.Client.RegisterNodeAsync(node, control.Headers(), cancellationToken: Ct);
        return (node, new() { TenantId = forge.Identity.Tenant, RepositoryId = request.RepositoryId, BuildId = build.BuildId });
    }

    private static async Task<IndexBuild> BuildAsync(ForgeTestFixture forge)
    {
        await using var db = forge.Identity.TenantDb();
        return await db.IndexBuilds.AsNoTracking().SingleAsync(Ct);
    }

    // Ages the build past its due time; advancing a Control host clock cannot change PostgreSQL authority.
    private static Task DueAsync(EngineControlFixture control) => BuildLeaseRecords.DueAsync(control, Ct);

    private static Task ExpireAsync(EngineControlFixture control) => BuildLeaseRecords.ExpireAsync(control, Ct);

    [Fact]
    public async Task Rate_limited_clone_access_numbers_attempts_without_counting_them()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await ControlAsync(forge);
        var (node, _) = await StartAsync(forge, control);
        var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        forge.ProviderStatus = 429;
        for (var number = 1; number <= 4; number++)
        {
            Assert.Empty((await client.ClaimBuildsAsync(Claim(node), control.Headers(), cancellationToken: Ct)).Assignments);
            var build = await BuildAsync(forge);
            Assert.Equal((IndexBuildState.Pending, number, 0), (build.State, build.CurrentAttemptNumber, build.AttemptsUsed));
            await DueAsync(control);
        }
        // The 429s of the App token requests blocked the scope; once the block passes, the next claim reaches the forge.
        forge.ProviderStatus = 201;
        await using (var system = forge.Identity.SystemDb()) Assert.True(await system.ForgeThrottles.ExecuteDeleteAsync(Ct) > 0);
        await control.Client.HeartbeatAsync(new() { Node = node.Node, Sequence = 1 }, control.Headers(), cancellationToken: Ct);
        var assignment = Assert.Single((await client.ClaimBuildsAsync(Claim(node), control.Headers(), cancellationToken: Ct)).Assignments);
        Assert.Equal(5u, assignment.Content.Build.Attempt);
        Assert.Equal(1, (await BuildAsync(forge)).AttemptsUsed);
    }

    [Fact]
    public async Task Other_clone_access_failures_count_until_the_build_fails()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await ControlAsync(forge);
        var (node, _) = await StartAsync(forge, control);
        var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        forge.ProviderStatus = 403;
        for (var number = 1; number <= 3; number++)
        {
            Assert.Empty((await client.ClaimBuildsAsync(Claim(node), control.Headers(), cancellationToken: Ct)).Assignments);
            var build = await BuildAsync(forge);
            Assert.Equal((number < 3 ? IndexBuildState.Pending : IndexBuildState.Failed, number, number), (build.State, build.CurrentAttemptNumber, build.AttemptsUsed));
            await DueAsync(control);
        }
        var calls = forge.ProviderCalls;
        Assert.Empty((await client.ClaimBuildsAsync(Claim(node), control.Headers(), cancellationToken: Ct)).Assignments);
        Assert.Equal(calls, forge.ProviderCalls);
    }

    // A clone-access response's limits are recorded with the deferral. The next claim's budget refuses the bucket they exhaust (after
    // the App token, which spends no allowance) or, under a hard block, every request: the claim defers until the reset or the end of
    // the block without using an attempt and without recording health.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_claim_refused_by_the_budget_defers_until_the_refusal_without_using_an_attempt(bool hardBlock)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await ControlAsync(forge);
        var (node, candidate) = await StartAsync(forge, control);
        var prepared = await control.Destination.InvokeSystemAsync(new ReserveBuildClaim { Caller = EngineControlFixture.Caller(), Candidate = candidate, Input = Claim(node) }, Ct);
        Assert.NotNull(prepared);
        var until = DateTimeOffset.UtcNow.AddMinutes(10);
        Assert.True(await control.Destination.InvokeSystemAsync(new DeferBuildClaim { Prepared = prepared, Failure = ForgeErrorCategory.RateLimited,
            Limits = [new() { Bucket = "core", Remaining = 0, Limit = 5000, ResetAt = until, BlockedUntil = hardBlock ? until : null, ObservedAt = DateTimeOffset.UtcNow }] }, Ct));
        var build = await BuildAsync(forge);
        Assert.Equal((IndexBuildState.Pending, 1, 0), (build.State, build.CurrentAttemptNumber, build.AttemptsUsed));
        Assert.Equal(DateTimeOffset.UtcNow.AddSeconds(30), build.DueAt!.Value, TimeSpan.FromSeconds(10));
        await using (var db = forge.Identity.TenantDb())
            await db.ForgeConnections.ExecuteUpdateAsync(x => x.SetProperty(c => c.LastErrorCategory, (ForgeErrorCategory?)null), Ct);

        await DueAsync(control);
        var calls = forge.ProviderCalls;
        var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        Assert.Empty((await client.ClaimBuildsAsync(Claim(node), control.Headers(), cancellationToken: Ct)).Assignments);
        Assert.Equal(calls + (hardBlock ? 0 : 1), forge.ProviderCalls);
        build = await BuildAsync(forge);
        Assert.Equal((IndexBuildState.Pending, 2, 0), (build.State, build.CurrentAttemptNumber, build.AttemptsUsed));
        Assert.Equal(until, build.DueAt!.Value, TimeSpan.FromSeconds(1));
        await using (var db = forge.Identity.TenantDb()) Assert.Null((await db.ForgeConnections.SingleAsync(Ct)).LastErrorCategory);
        Assert.Empty(await control.Destination.InvokeSystemAsync(new SelectBuildCandidates { Caller = EngineControlFixture.Caller(), Input = Claim(node) }, cancellationToken: Ct));
    }

    // An unassigned reservation that expires counts once however its settlement and its stale owner act on it; an assigned
    // attempt that expires was counted at assignment and is not counted again.
    [Fact]
    public async Task Expired_attempts_are_counted_once()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await ControlAsync(forge);
        var (node, candidate) = await StartAsync(forge, control);
        var prepared = await control.Destination.InvokeSystemAsync(new ReserveBuildClaim { Caller = EngineControlFixture.Caller(), Candidate = candidate, Input = Claim(node) }, Ct);
        Assert.NotNull(prepared);
        await ExpireAsync(control);
        Assert.False(await control.Destination.InvokeSystemAsync(new DeferBuildClaim { Prepared = prepared }, Ct));
        Assert.Null(await control.Destination.InvokeSystemAsync(new CommitBuildClaim { Caller = EngineControlFixture.Caller(), Input = Claim(node), Prepared = prepared,
            Access = new() { Repository = new() { ExternalRepositoryId = "42", Name = forge.BuildRepository.FullName, CloneUrl = forge.BuildRepository.CloneUrl,
                Archived = false, Disabled = false, Fork = false, Visibility = RepositoryVisibility.Private } } }, Ct));
        var build = await BuildAsync(forge);
        Assert.Equal((IndexBuildState.Pending, 1, 1), (build.State, build.CurrentAttemptNumber, build.AttemptsUsed));

        var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        await control.Client.HeartbeatAsync(new() { Node = node.Node, Sequence = 1 }, control.Headers(), cancellationToken: Ct);
        Assert.Equal(2u, Assert.Single((await client.ClaimBuildsAsync(Claim(node), control.Headers(), cancellationToken: Ct)).Assignments).Content.Build.Attempt);
        Assert.Equal(2, (await BuildAsync(forge)).AttemptsUsed);
        await ExpireAsync(control);
        build = await BuildAsync(forge);
        Assert.Equal((IndexBuildState.Pending, 2, 2), (build.State, build.CurrentAttemptNumber, build.AttemptsUsed));
    }
}
