using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Corfedo.Engine.Protocol.V1;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Indexing.Transport;

[CollectionDefinition("Indexing ingress saturation", DisableParallelization = true)]
public sealed class IndexingIngressCollection;

[Collection("Indexing ingress saturation")]
[Trait("Category", "Integration")]
public sealed class IndexingIngressTests
{
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Completion_and_renewal_have_eight_database_calls_and_only_thirty_two_waiters(bool renewal)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var probe = new ProductConnectionProbe(forge.ObservedConnectionString, forge.Identity.Database.ConnectionString);
        await using var control = await EngineControlFixture.CreateAsync(TestOperations.Operations, identity: forge.Identity, configure: forge.ConfigureControl, files: forge.ControlFiles, connection: probe.ConnectionString);
        var (_, input) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, control);
        await using var blocker = forge.Identity.SystemDb(); await using var transaction = await blocker.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await blocker.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"engine-node:" + input.Authority.Node.NodeId}, 0))", cancellationToken: TestContext.Current.CancellationToken);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        async Task<StatusCode> Call()
        {
            try
            {
                if (renewal) Assert.Equal(LeaseDecision.Accepted, (await client.RenewBuildLeaseAsync(new() { Authority = input.Authority }, control.Headers(), cancellationToken: timeout.Token)).Decision);
                else Assert.Equal(CompletionDecision.Received, (await client.CompleteBuildAsync(input, control.Headers(), cancellationToken: timeout.Token)).Decision);
                return StatusCode.OK;
            }
            catch (RpcException error) { return error.StatusCode; }
        }
        // Finite deliberate overload: forty admitted calls and eight immediate refusals.
        var calls = Enumerable.Range(0, 48).Select(_ => Call()).ToArray();
        try
        {
            await Eventual.UntilAsync(() => Task.FromResult(calls.Count(x => x.IsCompleted) >= 8), "bounded indexing ingress refusal", TimeSpan.FromSeconds(10));
            Assert.Equal(8, calls.Count(x => x.IsCompleted));
            Assert.All(calls.Where(x => x.IsCompleted), call => Assert.Equal(StatusCode.ResourceExhausted, call.Result));
            await Eventual.UntilAsync(async () => await probe.OpenConnectionsAsync() == 8, "eight active database calls", TimeSpan.FromSeconds(5));
        }
        finally { await transaction.RollbackAsync(TestContext.Current.CancellationToken); }
        var results = await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.Equal(8, results.Count(x => x == StatusCode.ResourceExhausted));
        Assert.Equal(40, results.Count(x => x == StatusCode.OK));
        Assert.Equal(StatusCode.OK, await Call());
        await using var check = forge.Identity.TenantDb();
        Assert.Equal(1, (await check.CompletionCapacities.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Outstanding);
        Assert.Equal(renewal ? 0 : 1, await check.AuditEvents.CountAsync(x => x.Action == "indexing.completion.received", cancellationToken: TestContext.Current.CancellationToken));
    }
}
