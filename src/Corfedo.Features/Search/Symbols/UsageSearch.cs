using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Runtime.Security;
using Google.Protobuf;
using Corfedo.Features.Search.Engine;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Reads;

namespace Corfedo.Features.Search.Symbols;

/// <summary>
/// Usage search: every group finds the uses of one identifier with the engine's FindUsages. Its hits' order keys follow the file position,
/// as each group scans; a group's next is the last file it examined, and pages merge as search pages do.
/// </summary>
public sealed class UsageSearch : SearchStrategy
{
    public const int MaximumNameBytes = 256, MaximumPathRegexBytes = 256;

    // Name, path regex and language of every group's request; scope, builds, page bounds, budget and position are set per call.
    private readonly FindUsagesRequest _template;

    private UsageSearch(FindUsagesRequest template, SearchOptions options, byte[] intent) : base(options, intent) => _template = template;

    internal override ReadContinuationKind ContinuationKind => ReadContinuationKind.Usages;

    /// <param name="language">An engine language identifier, as <see cref="CodeLanguages.Resolve"/> returns it.</param>
    public static UsageSearch Create(string name, string? pathRegex, string? language, SearchOptions options, SearchScope? scope,
        IReadOnlyList<ScopeClause> qualifiers)
    {
        if (!Identifier(name)) throw new OperationFailure(FailureCode.InvalidArgument,
            "A usage search takes one identifier of letters, digits, _ and $, not starting with a digit, of at most 256 bytes.");
        if (pathRegex is not null && (pathRegex.Length == 0 || Encoding.UTF8.GetByteCount(pathRegex) > MaximumPathRegexBytes))
            throw new OperationFailure(FailureCode.InvalidArgument, "A usage search path regular expression has 1 to 256 bytes.");
        if (options.ResultType != SearchResultType.FileMatch)
            throw new OperationFailure(FailureCode.InvalidArgument, "A usage search returns file matches.");
        var template = new FindUsagesRequest { Name = name };
        if (pathRegex is not null) template.PathRegex = pathRegex;
        if (language is not null) template.Language = language;
        return new(template, options, SearchIntent.UsagesHash(template, options, scope, qualifiers));
    }

    // Letters, digits, _ and $, not starting with a digit: a subset of what the engine accepts, so a valid name is never rejected there.
    internal static bool Identifier(string name)
    {
        if (name.Length == 0 || Encoding.UTF8.GetByteCount(name) > MaximumNameBytes || !name.EnumerateRunes().All(x => Rune.IsLetter(x)
            || Rune.IsDigit(x) || x.Value is '_' or '$')) return false;
        return !Rune.IsDigit(Rune.GetRuneAt(name, 0));
    }

    // A usage search ranks no modules, so it never runs the module ranking rounds.
    internal override PreparedSearchRequest Prepare(SearchExecutionGroup group, PreparedCodeRead read, bool roundsMode) => new Prepared(Request(group, new()));
    // Usage keys hold the projection byte 4 and the file position.
    internal override bool Continues(ByteString position) => SearchRankComparer.Valid(position) && position[0] == 4;
    internal override ByteString Start => SearchRankComparer.Start(4);

    public FindUsagesRequest Request(SearchExecutionGroup group, ExecutionBudget budget, ByteString? searchAfter = null)
    {
        var options = Options;
        var request = _template.Clone();
        request.Scope = group.Scope();
        request.Builds = group.Pins();
        request.PageSize = options.PageSize;
        request.SnippetBytes = options.SnippetBytes;
        request.MaxFileBytes = options.MaxFileBytes;
        request.MaxRangesPerHit = options.MaxRangesPerHit;
        request.Budget = budget.Clone();
        request.After = searchAfter ?? ByteString.Empty;
        return Bounded(request);
    }

    /// <summary>
    /// A usage page as a search page: next is the key of the last file examined, so the page holds every use up to it. A scan that
    /// stopped before it examined a file, with next at the position or a first page without next, did not progress.
    /// </summary>
    internal static SearchResponse Page(FindUsagesResponse response, ByteString? position) => response.ResultCase switch
    {
        FindUsagesResponse.ResultOneofCase.Page when response.Page is { Execution: { } execution } page
            && Stop(execution) is { } reason && page.Results.Count == 0 && (page.Next.IsEmpty ? position is null : page.Next == position)
            => new() { NoProgress = new() { Reason = reason, Execution = execution } },
        FindUsagesResponse.ResultOneofCase.Page when response.Page is { Execution: { } execution } page => new()
        {
            Page = new() { ResultType = SearchResultType.FileMatch, Results = { page.Results.Select(x => new SearchResult { File = x }) },
                Execution = execution, Next = page.Next }
        },
        FindUsagesResponse.ResultOneofCase.MissingBuilds => new() { MissingBuilds = response.MissingBuilds },
        FindUsagesResponse.ResultOneofCase.InvalidQuery => new() { InvalidQuery = response.InvalidQuery },
        _ => new()
    };

    // The first stop among the partial reasons, in the order NoSearchProgress gives them; null without one.
    private static PartialReason? Stop(ExecutionSummary execution) =>
        new[] { PartialReason.Cancelled, PartialReason.Deadline, PartialReason.WorkLimit, PartialReason.OutputTruncated }
            .Cast<PartialReason?>().FirstOrDefault(x => execution.PartialReasons.Contains(x!.Value));

    // Sends share the prepared pins instead of copying them: no send modifies them.
    private sealed class Prepared(FindUsagesRequest request) : PreparedSearchRequest
    {
        private readonly FindUsagesRequest _unpinned = Unpinned(request);

        private static FindUsagesRequest Unpinned(FindUsagesRequest request)
        {
            var copy = request.Clone();
            copy.Builds = null;
            return copy;
        }

        internal override async Task<SearchResponse> SendAsync(EngineSearchCall engine, EngineReadNode node, ExecutionBudget budget,
            ByteString? position, DateTime deadline, Action dispatched, CancellationToken cancellationToken)
        {
            var message = _unpinned.Clone();
            message.Builds = request.Builds;
            message.Budget = budget.Clone();
            message.After = position ?? ByteString.Empty;
            return Page(await engine.ExecuteAsync(node, message, deadline, dispatched, cancellationToken), position);
        }
    }
}
