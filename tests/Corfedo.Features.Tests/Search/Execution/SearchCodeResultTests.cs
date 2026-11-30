using Corfedo.Client.Transport;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Scope;
using MessagePack;
using static Corfedo.Testing.Application.Search.ExecutionRoutes;

namespace Corfedo.Features.Tests.Search.Execution;

[Trait("Category", "Unit")]
public sealed class SearchCodeResultTests
{
    // Mapping and wire evidence for large metadata scopes; this does not qualify engine execution at the same scope size.
    // Every page's scope is a count, and facets carry the repository name, so neither grows with the scope.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Ten_thousand_repositories_return_coverage_exceptions_totals_and_the_scope_on_every_page(bool continuation)
    {
        var node = Node("complete");
        var routes = Enumerable.Range(1, CodeReadLimits.MaximumRepositories).Select(i => Route(i, [node])).ToArray();
        var read = Snapshot(routes) with
        {
            IsContinuation = continuation,
            Selection = new() { Contexts = [], View = new() { Included = routes.Select(r => new ResolvedScopeRepository
                { RepositoryId = r.RepositoryId, Provider = "GitHub", ForgeOrigin = "https://forge.example", Name = new string('x', 256) }).ToArray() } }
        };
        var complete = new SearchExecutionGroup(read.Authority.TenantId, routes[..^2]);
        var partial = new SearchExecutionGroup(read.Authority.TenantId, [routes[^2]]);
        var strategy = new TreeSearch(new() { MatchAll = new() }, new() { PageSize = 20 });
        var plan = new SearchExecutionPlan { Strategy = strategy, UnavailableRepositories = [routes[^1].RepositoryId],
            Work = new[] { complete, partial }.Select(x => new SearchGroupWork { Group = x, Nodes = new HashSet<string>(), Request = strategy.Prepare(x, read) }).ToArray() };
        var page = SearchCodeResult.Map(new()
        {
            Read = read,
            Page = new() { Results = [], Progress = [
                new() { GroupId = complete.Id, State = SearchGroupState.Continuable },
                new() { GroupId = partial.Id, State = SearchGroupState.Partial, PartialReasons = [PartialReason.WorkLimit] }
            ] }
        }, plan);
        Assert.Equal(CodeSearchStatus.Partial, page.Status);
        Assert.Equal(new CodeSearchCoverageTotals { Total = 10000, Complete = 9998, Partial = 1, Unavailable = 1 }, page.Coverage);
        Assert.Equal(new long[] { 9999, 10000 }, page.Repositories.Select(x => x.RepositoryId));
        Assert.Equal([SearchPartialReason.WorkLimit], page.Repositories[0].PartialReasons);
        var wire = MessagePackSerializer.Serialize(new SearchCodeResponse { Page = page }, WireSerializer.Options, TestContext.Current.CancellationToken);
        Assert.True(wire.Length < Corfedo.Contracts.Execution.OperationMessages.MaximumBytes);
        var restored = MessagePackSerializer.Deserialize<SearchCodeResponse>(wire, WireSerializer.Options, TestContext.Current.CancellationToken).Page;
        Assert.Equal(page.Coverage, restored.Coverage);
        Assert.Equal(page.Repositories.Select(x => x.RepositoryId), restored.Repositories.Select(x => x.RepositoryId));
        Assert.Equal(10000, restored.Scope!.IncludedCount);
    }
}
