using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.History;
using Grpc.Core;
using static Corfedo.Features.Tests.Search.Execution.RankingRoundsWorld;
using static Corfedo.Testing.Application.Search.ReadEventsCapture;
using static Corfedo.Testing.Hosting.Search.SearchWorld;

namespace Corfedo.Features.Tests.Search.Execution;

[Trait("Category", "Integration")]
public sealed class RankingRoundsSearchTests
{
    // A search of two groups whose query may have a module text runs the module ranking rounds: its read event reports them ranked, and
    // its diagnostics list each group's attempts in every round beside its search attempts. A query without a module text runs one wave;
    // its read event reports no rounds and its groups have no rounds.
    [Fact]
    public async Task A_search_reports_its_ranking_rounds_in_the_read_event_and_the_diagnostics()
    {
        var capture = Capture();
        await using var f = await FixtureAsync(TestOperations.Register, capture, rankingRounds: true);
        await f.TwoGroupsAsync(); AnswerRounds(f);
        var gateway = f.Serving.Forge.Search(false); var ct = TestContext.Current.CancellationToken;

        var ranked = (await gateway.InvokeAsync(new SearchCodeRequest { Query = "retry budget", Options = new() { IncludeDiagnostics = true } },
            f.Authority, ct)).Page;
        Assert.Equal(2, Sent(x => x.StatisticsRequests, f).Count()); Assert.Equal(2, Sent(x => x.RankRequests, f).Count());
        Assert.NotEmpty(ranked.Results); Assert.Equal(GatewayRankingRoundsOutcome.Ranked, Assert.Single(capture.Messages).RankingRoundsOutcome);
        Assert.Equal(2, ranked.Diagnostics!.Groups.Count);
        Assert.All(ranked.Diagnostics.Groups, group =>
        {
            Assert.Equal(SearchAttemptOutcome.Ok, Assert.Single(group.Attempts).Outcome);
            Assert.Equal([(ModuleRankingRound.Statistics, 1, SearchAttemptOutcome.Ok), (ModuleRankingRound.Rank, 1, SearchAttemptOutcome.Ok)],
                group.Rounds!.Select(x => (x.Round, x.Pass, Assert.Single(x.Attempts).Outcome)));
        });

        var wave = (await gateway.InvokeAsync(new SearchCodeRequest { Query = "\"needle\"", Options = new() { IncludeDiagnostics = true } },
            f.Authority, ct)).Page;
        Assert.Equal(2, Sent(x => x.StatisticsRequests, f).Count()); Assert.Equal(2, capture.Messages.Count);
        Assert.Equal(GatewayRankingRoundsOutcome.None, capture.Messages.Last().RankingRoundsOutcome);
        Assert.Equal(2, wave.Diagnostics!.Groups.Count); Assert.All(wave.Diagnostics.Groups, x => Assert.Null(x.Rounds));
    }

    // The read event reports how the rounds ended: ranked also with the empty ranking of parts without a term, parts that differ, fewer
    // than two groups when the other group has no statistics answer, and a rank request that a node rejects as invalid. A search that
    // fails reports how far its rounds got: unfinished when a query the engine does not run ends it in the statistics round, ranked when
    // it ends it in the search round.
    [Theory]
    [InlineData("no-terms", GatewayRankingRoundsOutcome.Ranked)] [InlineData("parts-differ", GatewayRankingRoundsOutcome.PartsDiffered)]
    [InlineData("group-lost", GatewayRankingRoundsOutcome.FewerThanTwoGroups)] [InlineData("rank-rejected", GatewayRankingRoundsOutcome.RankRejected)]
    [InlineData("statistics-invalid", GatewayRankingRoundsOutcome.Unfinished)] [InlineData("search-invalid", GatewayRankingRoundsOutcome.Ranked)]
    public async Task The_read_event_reports_how_the_rounds_ended(string shape, GatewayRankingRoundsOutcome rounds)
    {
        var capture = Capture();
        await using var f = await FixtureAsync(TestOperations.Register, capture, rankingRounds: true);
        var other = (ulong)await f.TwoGroupsAsync(); AnswerRounds(f, terms: shape != "no-terms");
        var invalid = new InvalidQuery { Reason = QueryError.TooDeep };
        foreach (var state in new[] { f.First, f.Second })
        {
            var statistics = state.OnStatistics!; var rank = state.OnRank!;
            state.OnStatistics = async (request, context) =>
            {
                if (shape == "group-lost" && Repository(request) == other) throw new RpcException(new(StatusCode.Internal, "Controlled engine failure."));
                var response = await statistics(request, context);
                if (shape == "parts-differ" && Repository(request) == other) response.Statistics.Statistics.Revision = 2;
                return response;
            };
            state.OnRank = (request, context) => shape == "rank-rejected" && Repository(request) == other
                ? throw new RpcException(new(StatusCode.InvalidArgument, "Controlled rank request rejection.")) : rank(request, context);
            if (shape == "statistics-invalid") state.OnStatistics = (_, _) => Task.FromResult(new ModuleStatisticsResponse { InvalidQuery = invalid });
            if (shape == "search-invalid") state.OnCall = (_, _) => Task.FromResult(new SearchResponse { InvalidQuery = invalid });
        }

        var search = f.Serving.Forge.Search(false).InvokeAsync(new SearchCodeRequest { Query = "retry budget" }, f.Authority, TestContext.Current.CancellationToken);
        if (shape.EndsWith("-invalid", StringComparison.Ordinal))
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await search)).Code);
        else await search;
        Assert.Equal(2, Sent(x => x.StatisticsRequests, f).Count());
        Assert.Equal(shape is "rank-rejected" or "search-invalid" ? 2 : 0, Sent(x => x.RankRequests, f).Count());
        Assert.Equal(rounds, Assert.Single(capture.Messages).RankingRoundsOutcome);
    }
}
