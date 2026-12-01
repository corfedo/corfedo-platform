using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.History;
using Corfedo.Features.Search.Reads;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Corfedo.Testing.Hosting.Search.SearchWorld;
using Corfedo.Features.Search.Engine;

namespace Corfedo.Features.Tests.Search.History;

[Trait("Category", "Integration")]
public sealed class SearchCodeReadEventTests
{
    // A real read event, queued in the process's read channel, records history in one separate batch transaction; the warm terminal search issues no request database commands.
    // The controlled authenticated engine endpoint observes no retained product connection, and both local and mTLS application paths use the same handler.
    [Fact]
    public async Task Real_read_event_queue_records_outside_the_search_database_budget()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, observeSessions: true);
        var prepared = await f.Serving.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead(), TestContext.Current.CancellationToken);
        var pool = f.Serving.Forge.GatewayServices.GetRequiredService<EngineConnections>();
        foreach (var node in prepared.Repositories.SelectMany(x => x.Replicas).Select(x => x.Node).Distinct())
            using (pool.Get(node)) { }
        var observed = -1;
        f.First.OnCall = f.Second.OnCall = async (request, context) =>
        {
            observed = await f.Serving.Forge.Observation.Probe.OpenConnectionsAsync(context.CancellationToken);
            return new SearchResponse { Page = new() { ResultType = request.Options.ResultType, Execution = new() { WorkUnits = 10 } } };
        };
        f.Commands.Reset();
        var result = (await f.Serving.Forge.Search(false).InvokeAsync(new SearchCodeRequest { Query = "needle", History = SearchHistoryRecording.ExplicitSubmission }, f.Authority, TestContext.Current.CancellationToken)).Page;
        Assert.Equal(CodeSearchStatus.Complete, result.Status); Assert.Empty(result.Results); Assert.Equal(0, observed);
        var publisher = f.Serving.Forge.GatewayServices.GetRequiredService<GatewayReadCompletedPublisher>();
        await Eventual.UntilAsync(() => Task.FromResult(publisher.ReservedBytes == 0), "search read event drain");
        Assert.Equal(0, publisher.DroppedEvents); Assert.Equal(0, publisher.FailedBatches);
        var commands = f.Commands.ContextCommands.ToArray();
        var historyContext = Assert.Single(commands.Where(x => x.Sql.Contains("INSERT INTO catalog.search_history", StringComparison.Ordinal))
            .Select(x => x.ContextId).Distinct());
        Assert.NotEqual(Guid.Empty, historyContext);
        var requestCommands = commands.Where(x => x.ContextId != historyContext).ToArray(); Assert.Empty(requestCommands);
        Assert.All(requestCommands, x => Assert.Contains("Gateway compact authority", x.Sql));
        Assert.Equal(historyContext, Assert.Single(f.Commands.TransactionContexts));
        Assert.Equal(1, f.Commands.TransactionStarts); Assert.Equal(1, f.Commands.TransactionCommits); Assert.Equal(0, f.Commands.TransactionRollbacks);
        await using var db = f.Serving.Forge.Identity.TenantDb(); Assert.Equal("needle", (await db.SearchHistoryEntries.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Query);
    }
}
