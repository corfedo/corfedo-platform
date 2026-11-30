using Corfedo.Contracts.Search;
using Corfedo.Features.Search.Reads.Content;
using Corfedo.Features.Search.Scope;

namespace Corfedo.Features.Search.Execution;

internal static class SearchCodeResult
{
    public static CodeSearchPage Map(CompletedSearch completed, SearchExecutionPlan plan)
    {
        var page = completed.Page;
        var groups = plan.Groups.SelectMany(g => g.Builds.Select(b => (b.RepositoryId, g.Id))).ToDictionary(x => x.RepositoryId, x => x.Id);
        var members = plan.Groups.SelectMany(g => g.Builds.Select(b => (b.RepositoryId, Group: g))).ToDictionary(x => x.RepositoryId, x => x.Group);
        var progress = page.Progress.ToDictionary(x => x.GroupId);
        var names = completed.Read.Names();
        var coverage = completed.Read.Repositories.Select(r =>
        {
            var item = groups.TryGetValue(r.RepositoryId, out var group) ? progress[group] : null;
            return new CodeSearchCoverage { RepositoryId = r.RepositoryId, Repository = names[r.RepositoryId],
                State = item is null ? SearchCoverageState.Unavailable : State(item.State),
                Failure = item is null && r.BuildId is null ? SearchCoverageFailure.NotIndexed : (SearchCoverageFailure)(item?.Failure ?? SearchCallFailure.Unavailable),
                // Reasons and work from a mixed private group may disclose revoked scope; only its non-exact coverage state survives.
                PartialReasons = page.ScopeReduced ? [] : item?.PartialReasons.Select(x => (SearchPartialReason)x).ToArray() ?? [] };
        }).ToArray();
        var status = coverage.All(x => x.State == SearchCoverageState.Unavailable) ? CodeSearchStatus.Unavailable
            : page.ScopeReduced || coverage.Any(x => x.State is SearchCoverageState.Partial or SearchCoverageState.Unavailable)
                ? CodeSearchStatus.Partial : CodeSearchStatus.Complete;
        var result = new CodeSearchPage { Status = status, Scope = completed.Read.Selection!.Summary(), ScopeReduced = page.ScopeReduced,
            OutputTruncated = page.OutputTruncated, Continuation = completed.Continuation, UnsearchedTexts = page.UnsearchedTexts,
            Repositories = coverage.Where(x => x.State is SearchCoverageState.Partial or SearchCoverageState.Unavailable).ToArray(),
            Coverage = new() { Total = coverage.Length,
                Complete = coverage.Count(x => x.State is SearchCoverageState.Complete or SearchCoverageState.Continuable),
                Partial = coverage.Count(x => x.State == SearchCoverageState.Partial),
                Unavailable = coverage.Count(x => x.State == SearchCoverageState.Unavailable) },
            ResultType = (CodeResultType)page.ResultType,
            Results = page.Results.Select(x => x.ResultCase switch
            {
                Corfedo.Engine.Protocol.V1.SearchResult.ResultOneofCase.File => (CodeSearchResult)new CodeFileSearchResult
                {
                    Source = Source(names, members, x.File.Position.RepositoryId), Path = x.File.File.Path, Language = x.File.Language,
                    ContentMatch = x.File.ContentMatch is not { } content ? null : new()
                    {
                        Ranges = content.Ranges.Select(r => new CodeByteRange { Start = r.Start, End = r.End }).ToArray(),
                        RangesTruncated = content.RangesTruncated, ChunksTruncated = content.ChunksTruncated,
                        Chunks = content.Chunks.Select(ReadCodeChunksHandler.Chunk).ToArray()
                    }
                },
                Corfedo.Engine.Protocol.V1.SearchResult.ResultOneofCase.Repository => new CodeRepositorySearchResult
                {
                    RepositoryId = checked((long)x.Repository.RepositoryId), Repository = names[checked((long)x.Repository.RepositoryId)]
                },
                _ => throw new Corfedo.Contracts.Execution.OperationFailure(Corfedo.Contracts.Execution.FailureCode.Unavailable, "Invalid search result variant.")
            }).ToArray(),
            Execution = page.Execution is null ? null : new() { WorkUnits = page.Execution.WorkUnits, ArtifactsExamined = page.Execution.ArtifactsExamined,
                RetainedResults = page.Execution.RetainedResults, PartialReasons = page.Execution.PartialReasons.Select(x => (SearchPartialReason)x).ToArray() } };
        return result with { RepositoryTable = SearchRepositoryTable.Build(completed.Read.Selection, result) };
    }

    internal static SearchCoverageState State(SearchGroupState state) => state switch
    {
        SearchGroupState.CompleteExhausted => SearchCoverageState.Complete, SearchGroupState.Continuable => SearchCoverageState.Continuable,
        SearchGroupState.Partial => SearchCoverageState.Partial, _ => SearchCoverageState.Unavailable
    };

    internal static CodeSourceRevision Source(IReadOnlyDictionary<long, string> names,
        IReadOnlyDictionary<long, SearchExecutionGroup> members, ulong repository)
    {
        var id = checked((long)repository);
        return new() { Repository = names[id], RepositoryId = id, Revision = members[id].Revision(repository) };
    }
}
