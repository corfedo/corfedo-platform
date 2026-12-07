using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Engine;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Reads;
using Google.Protobuf;
using static Corfedo.Testing.Hosting.Search.SearchWorld;

namespace Corfedo.Features.Tests.Search.Execution;

/// <summary>
/// The fake engine of the module ranking rounds and plans of one-repository groups. Each repository has <see cref="ModulesPerRepository"/>
/// modules named m00, m01, ... with fixed scores. A statistics part has one term and a terms digest of 32 zero bytes, and names its
/// group's first repository in its module count; a node ranks the modules of its pinned repositories by score; a ranked search returns
/// one file per supplied module, at the module's position in its repository, with a relevance that falls with the module's rank, and
/// states the supplied ranking. A search without a supplied ranking returns <see cref="Page"/> and states the node's own ranking. Every
/// answer spends at most 10 work units.
/// </summary>
internal static class RankingRoundsWorld
{
    public const int ModulesPerRepository = 40;

    public static void AnswerRounds(CallFixture f, bool terms = true)
    {
        foreach (var state in new[] { f.First, f.Second })
        {
            state.OnStatistics = (request, _) => Task.FromResult(new ModuleStatisticsResponse { Statistics = new()
                { Statistics = Part(request.Builds.RepositoryIds[0], terms), Execution = Work(request.Budget) } });
            state.OnRank = (request, _) => Task.FromResult(Candidates(request));
            state.OnCall = (request, _) => Task.FromResult(Search(request));
        }
    }

    public static ModuleStatisticsPart Part(ulong repository, bool terms = true) => new()
    {
        Revision = 1, TermsDigest = ByteString.CopyFrom(new byte[32]), Modules = repository, FieldTokens = { 1, 1, 1, 1 },
        DocumentFrequencies = { terms ? new ulong[] { 1, 1, 1, 1 } : [] }
    };

    public static RankModulesResponse Candidates(RankModulesRequest request) => new()
    {
        Candidates = new()
        {
            Modules = { request.Builds.RepositoryIds.SelectMany(repository => Enumerable.Range(0, ModulesPerRepository)
                .Select(module => EngineOrderKeys.Modules(Score(repository, module), repository, Directory(module))))
                .Order(SearchRankComparer.Instance).Take(EngineLimits.MaxRankedModules).Select(key => new RankedModule { Order = key }) },
            Execution = Work(request.Budget)
        }
    };

    public static SearchResponse Search(SearchRequest request)
    {
        if (request.ModuleRanking is null)
        {
            var own = Page(request);
            own.Page.ModuleRanking = ModuleRankingSource.Node;
            return own;
        }
        var pins = request.Builds.Pins().ToDictionary(x => x.RepositoryId);
        var files = request.ModuleRanking.Modules.Select(module =>
        {
            var position = new FilePosition { RepositoryId = module.RepositoryId, FileOrdinal = uint.Parse(module.Directory[1..]) };
            return new SearchResult { File = new() { FileLength = 12, File = new() { Build = pins[module.RepositoryId], Path = module.Directory + "/code.cs" },
                Position = position, Order = EngineOrderKeys.File(1000 - module.Rank, position, module.Rank),
                ContentMatch = new() { Ranges = { new ByteRange { Start = 0, End = 1 } } } } };
        }).ToArray();
        var page = files.Take((int)request.Options.PageSize).ToArray();
        return new() { Page = new() { ResultType = request.Options.ResultType, Execution = Work(request.Budget), Results = { page },
            Next = files.Length > page.Length ? page[^1].File.Order : ByteString.Empty, ModuleRanking = ModuleRankingSource.Supplied } };
    }

    // The modules of the cut over the repositories, in rank order: score descending, then repository and directory, the first
    // MaxRankedModules.
    public static IReadOnlyList<(ulong Repository, string Directory)> Cut(IEnumerable<ulong> repositories) =>
        [.. repositories.SelectMany(repository => Enumerable.Range(0, ModulesPerRepository).Select(module => (Repository: repository, Module: module)))
            .OrderByDescending(x => Score(x.Repository, x.Module)).ThenBy(x => x.Repository).ThenBy(x => Directory(x.Module), StringComparer.Ordinal)
            .Take(EngineLimits.MaxRankedModules).Select(x => (x.Repository, Directory(x.Module)))];

    // The supplied ranking a group of the repositories receives from the cut over the corpus: its own modules with their ranks.
    public static IReadOnlyList<(ulong Repository, string Directory, uint Rank)> Ranking(IReadOnlyList<(ulong Repository, string Directory)> cut,
        IEnumerable<ulong> group) =>
        [.. cut.Select((module, rank) => (module.Repository, module.Directory, Rank: (uint)rank)).Where(x => group.Contains(x.Repository))];

    public static IReadOnlyList<(ulong Repository, string Directory, uint Rank)> Supplied(SearchRequest request) =>
        [.. request.ModuleRanking.Modules.Select(x => (x.RepositoryId, x.Directory, x.Rank))];

    // A read of synthetic repositories 1001, 1002, ... with copies of the served repository's pins and both its replicas; real enrolled
    // endpoint credentials come from the shared PostgreSQL fixture.
    public static PreparedCodeRead Synthetic(PreparedCodeRead real, int repositories)
    {
        var source = real.Repositories[0];
        return real with { Repositories = [.. Enumerable.Range(1001, repositories).Select(id =>
        {
            var shards = source.Shards.Select(x => x with { ArtifactId = Guid.NewGuid() }).ToArray();
            return source with { RepositoryId = id, BuildId = Guid.NewGuid(), Shards = shards, Replicas = [.. source.Replicas.Select(x => x with { Shards = shards })] };
        })] };
    }

    // One plan group per repository of the read, planned from these groups by SearchExecutionGroups.Plan.
    public static SearchExecutionPlan Plan(PreparedCodeRead read, ReplicaSelector selector, ReadBudget budget, TreeSearch strategy) =>
        SearchExecutionGroups.Plan([.. read.Repositories.Select(route => Assert.Single(SearchExecutionGroups.Groups(read with { Repositories = [route] }, selector, budget)))],
            [], read, strategy);

    // The query has a text node, so it may have a module text.
    public static TreeSearch Strategy(SearchResultType type = SearchResultType.FileMatch) =>
        new(new() { Text = new() { Text = "retry budget" } }, new() { ResultType = type, MaxRangesPerHit = 32, PageSize = 20, SnippetBytes = 512, MaxFileBytes = 8 * 1024 * 1024 });

    public static ReadBudget Budget(ulong work = 1000, TimeProvider? clock = null) =>
        new(new() { Deadline = TimeSpan.FromSeconds(10), MaximumWorkUnits = work }, null, null, TestContext.Current.CancellationToken, clock);

    public static Task<ReadAdmission.RequestLease> Admission(CallFixture f, ReadBudget budget) =>
        new ReadAdmission(new()).EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);

    public static Task<SearchExecution> ExecuteAsync(CallFixture f, SearchExecutionPlan plan, PreparedCodeRead snapshot, ReadBudget budget,
        ReadAdmission.RequestLease admission, ReadExecutionOptions? limits = null) =>
        new SearchExecutor(f.Call, limits ?? new()).ExecuteAsync(plan, snapshot, 2 * 1024 * 1024, budget, admission);

    // The diagnostics of the plan's group of the repository, whose index is the group's position in the plan.
    public static SearchGroupDiagnostics Diagnosed(SearchExecution execution, SearchExecutionPlan plan, ulong repository)
    {
        var index = plan.Work.Select((work, index) => (work, index)).Single(x => (ulong)x.work.Group.Builds[0].RepositoryId == repository).index;
        var group = execution.Groups[index];
        Assert.Equal(index, group.Index);
        return group;
    }

    // A group's rounds and passes, each with the outcome of its single attempt.
    public static (ModuleRankingRound Round, int Pass, SearchAttemptOutcome Outcome)[] Rounds(SearchGroupDiagnostics group) =>
        [.. group.Rounds!.Select(x => (x.Round, x.Pass, Assert.Single(x.Attempts).Outcome))];

    // The Search request the plan's strategy builds for the group of the sent request, with the sent budget, position and ranking, which
    // each call sets: a sent request equals it in every field.
    public static SearchRequest Planned(SearchExecutionPlan plan, PreparedCodeRead read, SearchRequest sent)
    {
        var work = plan.Work.Single(x => (ulong)x.Group.Builds[0].RepositoryId == Repository(sent));
        var request = ((TreeSearch)plan.Strategy).Request(work.Group, read, sent.Budget, sent.After.IsEmpty ? null : sent.After, plan.RoundsMode);
        if (sent.ModuleRanking is not null) request.ModuleRanking = sent.ModuleRanking;
        return request;
    }

    public static IEnumerable<T> Sent<T>(Func<QueryState, IEnumerable<T>> requests, CallFixture f) => requests(f.First).Concat(requests(f.Second));
    public static ulong Repository(SearchRequest request) => request.Builds.RepositoryIds[0];
    public static ulong Repository(RankModulesRequest request) => request.Builds.RepositoryIds[0];
    public static ulong Repository(ModuleStatisticsRequest request) => request.Builds.RepositoryIds[0];

    // Distinct per repository and module, exact in a float.
    private static float Score(ulong repository, int module) => (repository * 41 + (ulong)module) % 10007 * 7919 % 10007;
    private static string Directory(int module) => $"m{module:D2}";
    private static ExecutionSummary Work(ExecutionBudget budget) => new() { WorkUnits = Math.Min(10, budget.MaxWorkUnits) };
}
