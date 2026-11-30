using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Microsoft.EntityFrameworkCore;
using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Repositories;

namespace Corfedo.Features.Tests.Indexing;

[Collection("Indexing admission")]
[Trait("Category", "Integration")]
public sealed class CompletionCapacityTests
{
    // Isolate each installation, tenant and storage-byte limit. Competing hosts with distinct workers must admit exactly one attempt,
    // keep its single reservation, and leave refused work pending without consuming an attempt number or calling the forge.
    [Theory]
    [InlineData(1, 8, 8589934592L)]
    [InlineData(32, 1, 8589934592L)]
    [InlineData(32, 8, 268435456L)]
    public async Task Two_control_hosts_share_one_count_and_byte_reservation_and_quota_refusal_consumes_no_attempt(
        int maximum, int perTenant, long budget)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        forge.Pages[1] = new() { HasMore = false, Repositories = [ForgeTestFixture.Repository(42), ForgeTestFixture.Repository(43)] };
        forge.BuildRepositories.Add("42", ForgeTestFixture.Repository(42));
        forge.BuildRepositories.Add("43", ForgeTestFixture.Repository(43));
        var rule = await forge.CreateRuleAsync();
        await forge.DiscoverAsync(rule);
        var repositories = (await forge.Gateway(false).InvokeAsync(new ListRepositoriesRequest(), forge.Identity.Authority, TestContext.Current.CancellationToken)).Repositories;
        foreach (var repository in repositories)
        {
            await forge.Gateway(false).InvokeAsync(new RequestIndexBuildRequest { RepositoryId = repository.RepositoryId, ExpectedConfigurationRevision = 1, IdempotencyKey = Guid.NewGuid() }, forge.Identity.Authority, TestContext.Current.CancellationToken);
        }
        await using var first = await EngineControlFixture.CreateAsync(TestOperations.Operations, identity: forge.Identity, configure: forge.ConfigureControl, files: forge.ControlFiles, connection: forge.ObservedConnectionString);
        await using var second = await EngineControlFixture.CreateAsync(TestOperations.Operations, identity: forge.Identity, configure: forge.ConfigureControl, files: forge.ControlFiles, connection: forge.ObservedConnectionString, artifactRoot: first.Artifacts.Root);
        await using (var db = forge.Identity.SystemDb())
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE indexing.completion_capacity SET \"MaximumOutstanding\" = {maximum}, \"MaximumOutstandingPerTenant\" = {perTenant}, \"BudgetBytes\" = {budget}", cancellationToken: TestContext.Current.CancellationToken);
        var worker = EngineControlFixture.Registration(); await first.Client.RegisterNodeAsync(worker, first.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        var other = EngineControlFixture.Registration(); other.Node.NodeId = "second-indexer";
        var otherHeaders = second.Headers(other.Node.NodeId, NodeRole.Indexer);
        await second.Client.RegisterNodeAsync(other, otherHeaders, cancellationToken: TestContext.Current.CancellationToken);
        var request = new ClaimBuildsRequest { Node = worker.Node, AvailableSlots = 2 };
        var otherRequest = new ClaimBuildsRequest { Node = other.Node, AvailableSlots = 2 };
        var clients = new[] { new BuildCoordinator.BuildCoordinatorClient(first.Channel), new BuildCoordinator.BuildCoordinatorClient(second.Channel) };
        var results = await Task.WhenAll(clients[0].ClaimBuildsAsync(request, first.Headers(), cancellationToken: TestContext.Current.CancellationToken).ResponseAsync, clients[1].ClaimBuildsAsync(otherRequest, otherHeaders, cancellationToken: TestContext.Current.CancellationToken).ResponseAsync);
        var assignment = Assert.Single(results.SelectMany(x => x.Assignments));
        Assert.Equal(268435456UL, assignment.MaxOutputBytes);
        await using var check = forge.Identity.TenantDb();
        var capacity = await check.CompletionCapacities.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, capacity.Outstanding); Assert.Equal(268435456, capacity.ChargeBytes);
        Assert.Single(await check.IndexBuildAttempts.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(await check.IndexBuilds.Where(x => x.CurrentAttemptNumber == 0 && x.State == IndexBuildState.Pending).ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        var calls = forge.ProviderCalls;
        Assert.Empty((await clients[0].ClaimBuildsAsync(request, first.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Assignments);
        Assert.Equal(calls, forge.ProviderCalls);
    }

    [Fact]
    public async Task Rejection_releases_only_outstanding_count_and_retained_bytes_stop_further_indexing()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        await using var control = await EngineControlFixture.CreateAsync(TestOperations.Operations, identity: forge.Identity, configure: forge.ConfigureControl, files: forge.ControlFiles, connection: forge.ObservedConnectionString);
        var (worker, input) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, control);
        await using var db = forge.Identity.SystemDb();
        await db.Database.ExecuteSqlRawAsync("UPDATE indexing.completion_capacity SET \"BudgetBytes\" = 268435456", cancellationToken: TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(control.Artifacts.Source(input.Manifest), "invalid received output", TestContext.Current.CancellationToken);
        var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        Assert.Equal(CompletionDecision.Received, (await client.CompleteBuildAsync(input, control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Decision);
        await control.ProcessCompletionsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(CompletionDecision.Rejected, (await client.CompleteBuildAsync(input, control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Decision);
        var capacity = await db.CompletionCapacities.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, capacity.Outstanding); Assert.Equal(268435456, capacity.ChargeBytes);
        await BuildLeaseRecords.DueAsync(control, TestContext.Current.CancellationToken);
        var refused = await client.ClaimBuildsAsync(new() { Node = worker.Node, AvailableSlots = 2 }, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Empty(refused.Assignments); Assert.Equal(5000U, refused.RetryAfterMs);
        await using var tenant = forge.Identity.TenantDb();
        Assert.Single(await tenant.IndexBuildAttempts.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Equal(1, (await tenant.IndexBuilds.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).CurrentAttemptNumber);
    }
}
