using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Runtime.Security;
using Google.Protobuf;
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

    // The group's engine request, checked against the engine message limit; budget, position and deadline are set per call.
    internal abstract PreparedSearchRequest Prepare(SearchExecutionGroup group, PreparedCodeRead read);
    // Whether a continuation's position has the layout of this read's order keys.
    internal abstract bool Continues(ByteString position);
    // The key before every result of this read, a position that continues from the start.
    internal abstract ByteString Start { get; }

    private protected static T Bounded<T>(T request) where T : IMessage
    {
        if (request.CalculateSize() > CodeReadLimits.MaximumEngineMessageBytes)
            throw new OperationFailure(FailureCode.ResourceExhausted, "The complete search group exceeds the engine message limit.");
        return request;
    }
}

/// <summary>
/// The search: one <see cref="SearchAst"/> sent with the engine's Search, as file matches, file names or repositories. Every group's
/// request carries the read's whole repository scope with the group's build pins, so the groups a node answers rank modules alike.
/// </summary>
public sealed class TreeSearch : SearchStrategy
{
    private readonly SearchAst _query;

    public TreeSearch(SearchAst query, SearchOptions options, SearchScope? scope = null, IReadOnlyList<ScopeClause>? qualifiers = null)
        : base(options, SearchIntent.Hash(query, options, scope, qualifiers ?? [])) => _query = query.Clone();

    internal override ReadContinuationKind ContinuationKind => ReadContinuationKind.Search;
    internal override PreparedSearchRequest Prepare(SearchExecutionGroup group, PreparedCodeRead read) => new Prepared(Request(group, read, new()));
    internal override bool Continues(ByteString position) => SearchRankComparer.Layout(position, Options.ResultType);
    internal override ByteString Start => SearchRankComparer.Start(Options.ResultType switch
        { SearchResultType.FileName => 2, SearchResultType.Repository => 3, _ => 1 });

    public SearchRequest Request(SearchExecutionGroup group, PreparedCodeRead read, ExecutionBudget budget, ByteString? searchAfter = null)
    {
        var scope = read.Repositories.Select(x => x.RepositoryId).ToHashSet();
        if (read.Authority.TenantId != group.TenantId || !group.Builds.All(x => scope.Contains(x.RepositoryId)))
            throw new OperationFailure(FailureCode.InvalidArgument, "A search group must lie within the read scope.");
        return Bounded(new SearchRequest
        {
            Scope = new() { TenantId = EngineGuid.ToBytes(read.Authority.TenantId), RepositoryIds = { read.Repositories.Select(x => (ulong)x.RepositoryId) } },
            Query = _query.Clone(), Options = Options, Budget = budget.Clone(), Builds = group.Pins(), After = searchAfter ?? ByteString.Empty
        });
    }

    // Sends share the prepared scope and pins instead of copying them: no send modifies them.
    private sealed class Prepared(SearchRequest request) : PreparedSearchRequest
    {
        private readonly SearchRequest _shell = Shell(request);

        private static SearchRequest Shell(SearchRequest request)
        {
            var copy = request.Clone();
            copy.Builds = null;
            copy.Scope = null;
            return copy;
        }

        internal override Task<SearchResponse> SendAsync(EngineSearchCall engine, EngineReadNode node, ExecutionBudget budget,
            ByteString? position, DateTime deadline, Action dispatched, CancellationToken cancellationToken)
        {
            var message = _shell.Clone();
            message.Builds = request.Builds;
            message.Scope = request.Scope;
            message.Budget = budget.Clone();
            message.After = position ?? ByteString.Empty;
            return engine.ExecuteAsync(node, message, deadline, dispatched, cancellationToken);
        }
    }
}

/// <summary>A group's engine request prepared by the strategy: the RPC it is sent with, its answer read as a search response.</summary>
public abstract class PreparedSearchRequest
{
    internal abstract Task<SearchResponse> SendAsync(EngineSearchCall engine, EngineReadNode node, ExecutionBudget budget,
        ByteString? position, DateTime deadline, Action dispatched, CancellationToken cancellationToken);
}
