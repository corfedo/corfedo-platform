using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Runtime.Security;
using Google.Protobuf;
using Google.Protobuf.Collections;
using Corfedo.Features.Engine;
using Corfedo.Features.Search.Engine;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Reads;

namespace Corfedo.Features.Search.Execution;

/// <summary>
/// The engine side of one read, decided once when the plan is built from the captured read: each group's prepared request, the
/// continuation kind and the intent hash. Groups, the executor and the group call see only the planned group work; merge and
/// completion read the strategy.
/// </summary>
public abstract class SearchStrategy
{
    private readonly SearchOptions _options;
    private readonly byte[] _intent;

    private protected SearchStrategy(SearchOptions options, byte[] intent)
    {
        _options = options.Clone();
        _intent = intent.ToArray();
    }

    public SearchOptions Options => _options.Clone();
    public byte[] Intent => _intent.ToArray();
    internal abstract ReadContinuationKind ContinuationKind { get; }
    // Whether the strategy's searches rank modules, so that a request over several groups may run the module ranking rounds. Other
    // strategies run one wave whatever the replicas serve.
    internal virtual bool RanksModules => false;
    // Whether a search of this strategy over several groups needs one module ranking across them: its results rank by module rank and
    // its query may have a module text. False runs a request in the rounds mode as one wave of Search without a supplied ranking.
    internal virtual bool NeedsModuleRanking => false;

    // The group's engine request, checked against the engine message limit; budget, position and deadline are set per call. A request in
    // the rounds mode (roundsMode) is a PreparedRankingRequest.
    internal abstract PreparedSearchRequest Prepare(SearchExecutionGroup group, PreparedCodeRead read, bool roundsMode);
    // Whether a continuation's position has the layout of this read's order keys.
    internal abstract bool Continues(ByteString position);
    // The key before every result of this read, a position that continues from the start.
    internal abstract ByteString Start { get; }

    private protected static T Bounded<T>(T request) where T : IMessage
    {
        Bound(request.CalculateSize());
        return request;
    }

    // Fails the operation when a request of the encoded size exceeds the engine message limit.
    private protected static void Bound(long size)
    {
        if (size > CodeReadLimits.MaximumEngineMessageBytes)
            throw new OperationFailure(FailureCode.ResourceExhausted, "The complete search group exceeds the engine message limit.");
    }
}

/// <summary>
/// The search: one <see cref="SearchAst"/> sent with the engine's Search, as file matches, file names or repositories. A file's rank
/// depends on its module's rank in the search's module ranking. In the rounds mode every call of a group carries the group's
/// repositories as its scope with the group's build pins: the ranking comes from the rounds, or a node ranks the pinned builds itself.
/// Outside it every group's request carries the read's whole repository scope with the group's build pins, because a node without the
/// rounds ranks the modules of the request's scope, so the groups such nodes answer rank modules alike.
/// </summary>
public sealed class TreeSearch : SearchStrategy
{
    private readonly SearchAst _query;
    private readonly bool _needsModuleRanking;

    public TreeSearch(SearchAst query, SearchOptions options, SearchScope? scope = null, IReadOnlyList<ScopeClause>? qualifiers = null)
        : base(options, SearchIntent.Hash(query, options, scope, qualifiers ?? []))
    {
        _query = query.Clone();
        _needsModuleRanking = options.ResultType != SearchResultType.Repository && MayHaveModuleText(_query);
    }

    internal override ReadContinuationKind ContinuationKind => ReadContinuationKind.Search;
    internal override bool RanksModules => true;
    // A repository projection orders by repository ID and uses no module rank.
    internal override bool NeedsModuleRanking => _needsModuleRanking;
    // The prepared request checks the planned Search request against the engine message limit. Only a request in the rounds mode is a
    // PreparedRankingRequest, which measures the fixed fields of its requests while it checks.
    internal override PreparedSearchRequest Prepare(SearchExecutionGroup group, PreparedCodeRead read, bool roundsMode)
    {
        var request = Message(group, read, new(), null, roundsMode);
        return roundsMode ? new PreparedRanking(request) : new Prepared(request);
    }
    internal override bool Continues(ByteString position) => SearchRankComparer.Layout(position, Options.ResultType);
    internal override ByteString Start => SearchRankComparer.Start(Options.ResultType switch
        { SearchResultType.FileName => 2, SearchResultType.Repository => 3, _ => 1 });

    // The group's Search request: its scope is the group's repositories in the rounds mode, the read's whole scope otherwise.
    public SearchRequest Request(SearchExecutionGroup group, PreparedCodeRead read, ExecutionBudget budget, ByteString? searchAfter,
        bool roundsMode) =>
        Bounded(Message(group, read, budget, searchAfter, roundsMode));

    private SearchRequest Message(SearchExecutionGroup group, PreparedCodeRead read, ExecutionBudget budget, ByteString? searchAfter,
        bool roundsMode)
    {
        var scope = read.Repositories.Select(x => x.RepositoryId).ToHashSet();
        if (read.Authority.TenantId != group.TenantId || !group.Builds.All(x => scope.Contains(x.RepositoryId)))
            throw new OperationFailure(FailureCode.InvalidArgument, "A search group must lie within the read scope.");
        return new SearchRequest
        {
            Scope = roundsMode ? group.Scope()
                : new() { TenantId = EngineGuid.ToBytes(read.Authority.TenantId), RepositoryIds = { read.Repositories.Select(x => (ulong)x.RepositoryId) } },
            Query = _query.Clone(), Options = Options, Budget = budget.Clone(), Builds = group.Pins(), After = searchAfter ?? ByteString.Empty
        };
    }

    // Whether the engine may derive a module text from the query. It needs a ranking term and at least two contributors outside a
    // negation: the words of text nodes that put a token into their module text, and content literals (no field or the content field)
    // that are identifier phrases. Which words and literals contribute is the engine's analysis, so only a tree without a text node and
    // with at most one content literal outside a negation certainly has none; every other tree may have one. A literal of a field value
    // the engine does not define counts as a content literal.
    private static bool MayHaveModuleText(SearchAst query)
    {
        var literals = 0;
        return Contributes(query, ref literals);

        // True once the tree has a text node or a second content literal outside a negation; nothing under a negation contributes.
        // The walk allocates nothing: the counter of content literals goes by reference and children are visited by index.
        static bool Contributes(SearchAst node, ref int literals) => node.NodeCase switch
        {
            SearchAst.NodeOneofCase.AndNode => AnyContributes(node.AndNode.Children, ref literals),
            SearchAst.NodeOneofCase.OrNode => AnyContributes(node.OrNode.Children, ref literals),
            SearchAst.NodeOneofCase.Text => true,
            SearchAst.NodeOneofCase.Literal => !(node.Literal.HasField && node.Literal.Field is QueryField.Path or QueryField.Filename
                or QueryField.Extension or QueryField.SymbolName or QueryField.Language) && ++literals > 1,
            _ => false
        };

        static bool AnyContributes(RepeatedField<SearchAst> children, ref int literals)
        {
            for (var i = 0; i < children.Count; i++)
                if (Contributes(children[i], ref literals)) return true;
            return false;
        }
    }

    // The template of the group's Search requests: the planned request's options, its one field that a send copies. The planned request
    // has no position and no ranking; each send sets its own budget and position and shares the planned query, scope and pins.
    private static SearchRequest Shell(SearchRequest request) => new() { Options = request.Options };

    // A Search request is a clone of the shell, which holds the options; it shares the planned query, scope and pins instead of copying
    // them: no send modifies them. A supplied ranking is sent when present.
    private static SearchRequest Search(SearchRequest shell, SearchRequest request, ExecutionBudget budget, ByteString? position,
        ModuleRanking? ranking)
    {
        var message = shell.Clone();
        message.Query = request.Query;
        message.Builds = request.Builds;
        message.Scope = request.Scope;
        message.Budget = budget.Clone();
        message.After = position ?? ByteString.Empty;
        if (ranking is not null) message.ModuleRanking = ranking;
        return message;
    }

    // A group's request outside the rounds mode: Search without a supplied ranking. The planned Search request is checked against the
    // engine message limit here, its one measurement; no send measures its message.
    private sealed class Prepared : PreparedSearchRequest
    {
        private readonly SearchRequest _request;
        private readonly SearchRequest _shell;

        public Prepared(SearchRequest request)
        {
            Bound(request.CalculateSize());
            _request = request;
            _shell = Shell(request);
        }

        internal override Task<SearchResponse> SendAsync(EngineSearchCall engine, EngineReadNode node, ExecutionBudget budget,
            ByteString? position, DateTime deadline, Action dispatched, CancellationToken cancellationToken) =>
            engine.ExecuteAsync(node, Search(_shell, _request, budget, position, null), deadline, dispatched, cancellationToken);
    }

    // A group's request in the rounds mode. The statistics, rank and Search requests share the prepared scope, query and pins instead of
    // copying them: no send modifies them. The encoded sizes of the fixed fields are measured once, here, where the planned Search request
    // is checked against the engine message limit, the query once for both requests; the statistics request holds a subset of the
    // fields. No send measures its message.
    private sealed class PreparedRanking : PreparedRankingRequest
    {
        // A call sets only the deadline and the work units of its budget, so the budget with both at their maximum has the largest
        // encoding of any call's budget; the checks count it instead of the budget a call sends.
        private static readonly int LargestBudget = new ExecutionBudget { DeadlineMs = uint.MaxValue, MaxWorkUnits = ulong.MaxValue }.CalculateSize();
        private readonly SearchRequest _request;
        private readonly SearchRequest _shell;
        // The encoded size of the Search request without budget, position and ranking.
        private readonly long _search;
        // The encoded size of the RankModules request without budget and parts.
        private readonly long _rank;

        public PreparedRanking(SearchRequest request)
        {
            _request = request;
            _shell = Shell(request);
            var query = request.Query.CalculateSize();
            var scope = request.Scope.CalculateSize();
            var builds = request.Builds.CalculateSize();
            _search = _shell.CalculateSize() + Field(SearchRequest.QueryFieldNumber, query) + Field(SearchRequest.ScopeFieldNumber, scope)
                + Field(SearchRequest.BuildsFieldNumber, builds);
            Bound(_search + Field(SearchRequest.BudgetFieldNumber, request.Budget.CalculateSize()));
            _rank = Field(RankModulesRequest.ScopeFieldNumber, scope) + Field(RankModulesRequest.QueryFieldNumber, query)
                + Field(RankModulesRequest.BuildsFieldNumber, builds);
        }

        internal override Task<SearchResponse> SendAsync(EngineSearchCall engine, EngineReadNode node, ExecutionBudget budget,
            ByteString? position, DateTime deadline, Action dispatched, CancellationToken cancellationToken) =>
            engine.ExecuteAsync(node, Search(budget, position, null), deadline, dispatched, cancellationToken);

        internal override SearchRequest Search(ExecutionBudget budget, ByteString? position, ModuleRanking? ranking) =>
            TreeSearch.Search(_shell, _request, budget, position, ranking);

        internal override ModuleStatisticsRequest Statistics(ExecutionBudget budget) =>
            new() { Scope = _request.Scope, Query = _request.Query, Builds = _request.Builds, Budget = budget.Clone() };

        internal override RankModulesRequest Rank(ExecutionBudget budget, MeasuredStatisticsParts parts) =>
            new() { Scope = _request.Scope, Query = _request.Query, Builds = _request.Builds, Budget = budget.Clone(), Statistics = { parts.Parts } };

        internal override void CheckSearch(ByteString? position, ModuleRanking ranking) =>
            Bound(_search + Field(SearchRequest.BudgetFieldNumber, LargestBudget)
                + (position is null || position.IsEmpty ? 0 : CodedOutputStream.ComputeTagSize(SearchRequest.AfterFieldNumber) + CodedOutputStream.ComputeBytesSize(position))
                + Field(SearchRequest.ModuleRankingFieldNumber, ranking.CalculateSize()));

        internal override void CheckRank(MeasuredStatisticsParts parts) =>
            Bound(_rank + Field(RankModulesRequest.BudgetFieldNumber, LargestBudget) + parts.Size);
    }
}

/// <summary>A group's engine request prepared by the strategy: the RPC it is sent with, its answer read as a search response.</summary>
public abstract class PreparedSearchRequest
{
    internal abstract Task<SearchResponse> SendAsync(EngineSearchCall engine, EngineReadNode node, ExecutionBudget budget,
        ByteString? position, DateTime deadline, Action dispatched, CancellationToken cancellationToken);
}

/// <summary>
/// A group's request in the module ranking rounds. Its ModuleStatistics, RankModules and Search requests carry the same scope, query and
/// pins; budget, statistics parts, position and ranking are set per call. Planning checks the planned Search request, with an empty
/// budget and without position and ranking, against the engine message limit. A RankModules request and a Search request with a
/// supplied ranking are checked by <see cref="CheckRank"/> and <see cref="CheckSearch"/> before their pass or wave dispatches any call,
/// from the sizes of the fixed fields measured at preparation, the parts measured once per pass (<see cref="Measure"/>) and the group's
/// own ranking; one over the limit fails the operation with <see cref="FailureCode.ResourceExhausted"/>. The sends do not check.
/// </summary>
public abstract class PreparedRankingRequest : PreparedSearchRequest
{
    // The group's Search request with a supplied ranking: present, the node uses it (an empty one gives no file a module rank); null,
    // the node ranks the pinned builds.
    internal abstract SearchRequest Search(ExecutionBudget budget, ByteString? position, ModuleRanking? ranking);
    internal abstract ModuleStatisticsRequest Statistics(ExecutionBudget budget);
    // The group's RankModules request with every group's statistics part, forwarded unchanged.
    internal abstract RankModulesRequest Rank(ExecutionBudget budget, MeasuredStatisticsParts parts);
    // Fails with ResourceExhausted when the group's Search request with the position and the supplied ranking could exceed the engine
    // message limit with any call's budget. Of the request it measures only the ranking.
    internal abstract void CheckSearch(ByteString? position, ModuleRanking ranking);
    // Fails with ResourceExhausted when the group's RankModules request with the parts could exceed the engine message limit with any
    // call's budget. Constant time: it reads the size measured with the parts.
    internal abstract void CheckRank(MeasuredStatisticsParts parts);

    // The statistics parts of a rank pass, copied into an array the result owns, with their encoded size in a RankModules request,
    // measured once here for the check and the request of every group of the pass.
    internal static MeasuredStatisticsParts Measure(IEnumerable<ModuleStatisticsPart> parts)
    {
        ModuleStatisticsPart[] owned = [.. parts];
        var size = 0L;
        foreach (var part in owned) size += Field(RankModulesRequest.StatisticsFieldNumber, part.CalculateSize());
        return new(owned, size);
    }

    // The encoded size of a message field whose message encodes to length bytes.
    private protected static long Field(int number, int length) =>
        CodedOutputStream.ComputeTagSize(number) + CodedOutputStream.ComputeLengthSize(length) + (long)length;
}

/// <summary>
/// The statistics parts of one rank pass, every group's part in pass order, with their encoded size in a RankModules request. Created by
/// <see cref="PreparedRankingRequest.Measure"/>, so that every group's rank check and RankModules request of the pass take the same parts.
/// It holds the only reference to its array, so the parts cannot change after they were measured.
/// </summary>
public sealed class MeasuredStatisticsParts
{
    private readonly ModuleStatisticsPart[] _parts;

    internal MeasuredStatisticsParts(ModuleStatisticsPart[] parts, long size)
    {
        _parts = parts;
        Size = size;
    }

    internal IReadOnlyList<ModuleStatisticsPart> Parts => _parts;
    // The encoded size of the parts as RankModules statistics fields.
    internal long Size { get; }
}
