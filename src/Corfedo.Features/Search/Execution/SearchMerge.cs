using System.Text;
using Corfedo.Contracts.Search;
using Corfedo.Contracts.Execution;
using Corfedo.Engine.Protocol.V1;
using Google.Protobuf;

namespace Corfedo.Features.Search.Execution;

// Partial: the group's execution names a gap that continuing does not fill (an unavailable artifact or a skipped file), or the group
// stopped without a next. Continuable: not partial, and the group has a next or results the page did not deliver. Unavailable: the group
// failed or answered without progress, so its repositories were not searched.
public enum SearchGroupState { CompleteExhausted, Continuable, Partial, Unavailable }

public sealed record SearchGroupProgress
{
    public required Guid GroupId { get; init; }
    public required SearchGroupState State { get; init; }
    public SearchCallFailure Failure { get; init; }
    public IReadOnlyList<PartialReason> PartialReasons { get; init; } = [];
    public bool OutputTruncated { get; init; }
}

public sealed record MergedSearch
{
    public SearchResultType ResultType { get; init; }
    public required IReadOnlyList<SearchResult> Results { get; init; }
    public required IReadOnlyList<SearchGroupProgress> Progress { get; init; }
    public ExecutionSummary? Execution { get; init; }
    public bool ScopeReduced { get; init; }
    public bool OutputTruncated { get; init; }
    // The position the next page continues from: the last delivered result's key or the page's frontier; null when the page is the last.
    public ByteString? Next { get; init; }
    // The query's texts the engine did not search, which every group's page names alike; empty without a page.
    public IReadOnlyList<string> UnsearchedTexts { get; init; } = [];
}

/// <summary>
/// Merges the groups' pages by order key and retains only bounded global winners and small per-group progress, never every fan-out page.
/// A group's non-empty next is its frontier: it has returned every result ranked at or before it. The page ends at the lowest frontier of
/// the groups still going, so it holds every result of the scope ranked at or before it. A group that answered without progress or failed
/// is left out of the page and does not hold the frontier.
/// </summary>
public sealed class SearchMerge
{
    private readonly int _pageSize;
    private readonly SearchOptions _options;
    private readonly int _maximumHitBytes;
    private readonly SearchExecutionPlan _plan;
    private readonly HashSet<SearchExecutionGroup> _expected;
    private readonly SortedSet<Winner> _winners = new(Comparer<Winner>.Create((a, b) => SearchRankComparer.Instance.Compare(a.Position, b.Position)));
    private readonly Dictionary<Guid, Contribution> _groups = [];
    private long _hitBytes;
    private long _progressBytes;
    private ByteString? _cutoff;
    private ByteString? _byteCutoff;
    private string[]? _unsearched;
    private ulong _roundWork;
    private readonly ByteString? _searchAfter;
    private readonly SearchStrategy _strategy;

    // The plan's strategy supplies the options and the start of its order.
    public SearchMerge(SearchExecutionPlan plan, int maximumHitBytes, ByteString? searchAfter = null)
    {
        var options = plan.Strategy.Options;
        var pageSize = checked((int)options.PageSize);
        if (pageSize is < 1 or > CodeReadLimits.MaximumPageSize || maximumHitBytes is < 1 or > CodeReadLimits.MaximumHitBytes
            || plan.Groups.Count > CodeReadLimits.MaximumRepositories)
        {
            throw new OperationFailure(FailureCode.InvalidArgument, "Search merge requires bounded page and output sizes.");
        }

        _options = options;
        if (options.ResultType is not (SearchResultType.FileMatch or SearchResultType.FileName or SearchResultType.Repository)
            || options.MaxRangesPerHit is < 1 or > 256
            || searchAfter is not null && !SearchRankComparer.Valid(searchAfter)
            || plan.Groups.SelectMany(x => x.Builds).Select(x => x.RepositoryId).Distinct().Count() != plan.Groups.Sum(x => x.Builds.Count))
            throw new OperationFailure(FailureCode.InvalidArgument, "Invalid search projection, position or group ownership.");
        _plan = plan;
        _expected = plan.Groups.ToHashSet();
        _pageSize = pageSize;
        _maximumHitBytes = maximumHitBytes;
        _progressBytes = plan.Groups.Count * 512L;
        _searchAfter = searchAfter;
        _strategy = plan.Strategy;
    }

    // Call after receiving a wave and before retaining the next one. Response pins and references are validated before any payload is retained.
    public void Add(SearchExecutionGroup group, SearchPage page)
    {
        if (!_expected.Contains(group) || _groups.ContainsKey(group.Id) || _groups.Count >= CodeReadLimits.MaximumRepositories
            || page.Execution is null || page.Results.Count > CodeReadLimits.MaximumPageSize
            || page.CalculateSize() > CodeReadLimits.MaximumEngineMessageBytes)
            throw InvalidPage();
        var reasons = page.Execution.PartialReasons;
        if (page.ResultType != _options.ResultType || reasons.Any(x => x == PartialReason.Unspecified || !Enum.IsDefined(x))
            || _unsearched is not null && !_unsearched.SequenceEqual(page.UnsearchedTexts, StringComparer.Ordinal)) throw InvalidPage();
        var gap = reasons.Any(x => x is PartialReason.UnavailableArtifact or PartialReason.FilePolicySkip);
        var stopped = reasons.Any(x => x is not (PartialReason.UnavailableArtifact or PartialReason.FilePolicySkip));
        var previous = _searchAfter;
        foreach (var hit in page.Results)
        {
            ValidateResult(group, hit);
            var position = SearchRankComparer.Position(hit);
            if (!SearchRankComparer.Valid(position)
                || previous is not null && SearchRankComparer.Instance.Compare(previous, position) >= 0) throw InvalidPage();
            previous = position;
        }

        // The page holds every result ranked at or before a non-empty next, which lies strictly after the position.
        if (!page.Next.IsEmpty && (!SearchRankComparer.Valid(page.Next)
                || previous is not null && SearchRankComparer.Instance.Compare(previous, page.Next) > 0
                || _searchAfter is not null && SearchRankComparer.Instance.Compare(_searchAfter, page.Next) >= 0))
            throw InvalidPage();
        var metadataBytes = (long)page.Execution.CalculateSize();
        if (_progressBytes + metadataBytes > 16L * 1024 * 1024)
            throw new OperationFailure(FailureCode.ResourceExhausted, "Search merge progress exceeds its retained-byte limit.");
        _progressBytes += metadataBytes;
        var contribution = new Contribution
        {
            Group = group, Partial = gap || stopped && page.Next.IsEmpty, Frontier = page.Next.IsEmpty ? null : page.Next,
            Execution = page.Execution.Clone(), OutputTruncated = reasons.Contains(PartialReason.OutputTruncated)
        };
        _groups.Add(group.Id, contribution);
        _unsearched ??= [.. page.UnsearchedTexts];
        foreach (var hit in page.Results)
        {
            var position = SearchRankComparer.Position(hit);
            contribution.RemainingHits++;
            var bytes = hit.CalculateSize() + 8;
            if (bytes > _maximumHitBytes) throw new OperationFailure(FailureCode.ResourceExhausted, "A search hit exceeds the composed output allowance.");
            // Once the retained set is full, lower-ranked rows cannot become winners; avoid copying their protected payload.
            if (_cutoff is not null && SearchRankComparer.Instance.Compare(position, _cutoff) >= 0
                || _winners.Count == _pageSize && SearchRankComparer.Instance.Compare(position, _winners.Max!.Position) > 0)
            {
                Omit(position);
                continue;
            }
            var winner = new Winner { GroupId = group.Id, Hit = hit.Clone(), Position = position, Bytes = bytes };
            if (!_winners.Add(winner)) throw InvalidPage();
            _hitBytes += bytes;
            while (_winners.Count > _pageSize || _hitBytes > _maximumHitBytes)
            {
                var overBytes = _hitBytes > _maximumHitBytes && _winners.Count <= _pageSize;
                var worst = _winners.Max!;
                _winners.Remove(worst);
                _hitBytes -= worst.Bytes;
                Omit(worst.Position);
                if (overBytes && (_byteCutoff is null || SearchRankComparer.Instance.Compare(worst.Position, _byteCutoff) < 0)) _byteCutoff = worst.Position;
            }
        }
    }

    // A group that failed, or answered without progress with the engine's partial reasons; its repositories are not searched.
    public void Unavailable(SearchExecutionGroup group, SearchCallFailure failure = SearchCallFailure.Unavailable, IReadOnlyList<PartialReason>? reasons = null)
    {
        if (failure == SearchCallFailure.None || !Enum.IsDefined(failure) || !_expected.Contains(group) || _groups.Count >= CodeReadLimits.MaximumRepositories
            || !_groups.TryAdd(group.Id, new() { Group = group, Available = false, Failure = failure,
                Execution = new() { PartialReasons = { reasons ?? [] } } })) throw InvalidPage();
    }

    // The work of a validated answer of the module ranking rounds. Only its work counts in the page's execution summary: the examined
    // artifacts and retained results are those of the groups' searches, and a validated answer has no partial reason.
    internal void AddRoundWork(ulong workUnits) => _roundWork = checked(_roundWork + workUnits);

    // Final authority applies before the page is cut: results of repositories the caller lost take no part, and a group whose every
    // repository was lost holds no frontier. A group that keeps a repository keeps its frontier, which bounds the results of the
    // repositories it keeps. Filtering does not refill the page or change any engine group's frozen scope. The page holds the remaining
    // results ranked at or before the lowest frontier and continues from the last delivered result when the page size or the byte
    // allowance left a result out, otherwise from the frontier. Results after the frontier are found again by a later page. No key of a
    // lost repository is signed: when the frontier lies in one, the page continues from its last delivered result, and without one from
    // the position it started at, or from the start of the order on a first page; the next page reads without the lost repositories.
    // The page is truncated when the byte allowance left out a result at or before the frontier, or when a group stopped on its output
    // size where the page ends: its frontier is the page frontier, or neither has one. The page's work total is the work of the groups'
    // pages and of the module ranking rounds; a page of a reduced scope has no execution summary.
    public MergedSearch Finish(IReadOnlySet<long> allowedRepositories, bool scopeReduced)
    {
        scopeReduced |= _plan.UnavailableRepositories.Concat(_plan.Groups.SelectMany(x => x.Builds).Select(x => x.RepositoryId))
            .Any(x => !allowedRepositories.Contains(x));
        ByteString? frontier = null;
        foreach (var item in _groups.Values)
            if (item.Frontier is { } at && item.Group.Builds.Any(x => allowedRepositories.Contains(x.RepositoryId))
                && (frontier is null || SearchRankComparer.Instance.Compare(at, frontier) < 0)) frontier = at;
        var allowed = _winners.Where(x => allowedRepositories.Contains((long)SearchRankComparer.Repository(x.Hit)));
        var winners = (frontier is null ? allowed : allowed.TakeWhile(x => SearchRankComparer.Instance.Compare(x.Position, frontier) <= 0)).ToArray();
        var selected = winners.GroupBy(x => x.GroupId).ToDictionary(x => x.Key, x => x.Count());
        var progress = new List<SearchGroupProgress>();
        var execution = new ExecutionSummary { WorkUnits = _roundWork };
        foreach (var item in _plan.Groups.Select(group => _groups.GetValueOrDefault(group.Id)
            ?? new Contribution { Group = group, Available = false, Failure = SearchCallFailure.Unavailable }))
        {
            var state = !item.Available ? SearchGroupState.Unavailable : item.Partial ? SearchGroupState.Partial
                : item.Frontier is not null || selected.GetValueOrDefault(item.Group.Id) < item.RemainingHits ? SearchGroupState.Continuable
                : SearchGroupState.CompleteExhausted;
            progress.Add(new() { GroupId = item.Group.Id, State = state, Failure = item.Failure,
                PartialReasons = Array.AsReadOnly(item.Execution.PartialReasons.ToArray()), OutputTruncated = item.OutputTruncated });
            execution.WorkUnits = checked(execution.WorkUnits + item.Execution.WorkUnits);
            execution.ArtifactsExamined = checked(execution.ArtifactsExamined + item.Execution.ArtifactsExamined);
            execution.RetainedResults = checked(execution.RetainedResults + item.Execution.RetainedResults);
            foreach (var reason in item.Execution.PartialReasons) if (!execution.PartialReasons.Contains(reason)) execution.PartialReasons.Add(reason);
        }
        var results = winners.Select(x => x.Hit.Clone()).ToArray();
        var last = results.Length == 0 ? null : SearchRankComparer.Position(results[^1]);
        var resume = last ?? _searchAfter ?? _strategy.Start;
        var next = _cutoff is not null && (frontier is null || SearchRankComparer.Instance.Compare(_cutoff, frontier) <= 0) ? resume
            : frontier is null ? null
            : !scopeReduced || SearchRankComparer.Repository(frontier) is { } owner && allowedRepositories.Contains(checked((long)owner)) ? frontier
            : resume;
        var truncated = _byteCutoff is not null && (frontier is null || SearchRankComparer.Instance.Compare(_byteCutoff, frontier) <= 0)
            || _groups.Values.Any(x => x.OutputTruncated && EndsAt(x.Frontier, frontier));
        return new() { ResultType = _options.ResultType, Results = Array.AsReadOnly(results), Progress = Array.AsReadOnly(progress.ToArray()),
            Execution = scopeReduced ? null : execution, ScopeReduced = scopeReduced, OutputTruncated = truncated, Next = next,
            UnsearchedTexts = _unsearched ?? [] };
    }

    private void ValidateResult(SearchExecutionGroup group, SearchResult result)
    {
        if (_options.ResultType == SearchResultType.Repository)
        {
            if (result.ResultCase != SearchResult.ResultOneofCase.Repository
                || !group.Builds.Any(x => (ulong)x.RepositoryId == result.Repository.RepositoryId)) throw InvalidPage();
            return;
        }

        if (result.ResultCase != SearchResult.ResultOneofCase.File) throw InvalidPage();
        var file = result.File;
        if (file.Position is null || !group.Contains(file.Position) || file.File?.Build is null
            || !file.File.Build.Equals(group.Build(file.Position.RepositoryId)) || !CodeReadPath.Valid(file.File.Path)) throw InvalidPage();
        if (_options.ResultType == SearchResultType.FileName && file.ContentMatch is not null) throw InvalidPage();
        if (file.ContentMatch is not { } content) return;
        if (content.Ranges.Count > _options.MaxRangesPerHit || content.Chunks.Count > 100
            || _options.SnippetBytes == 0 && (content.Chunks.Count != 0 || content.ChunksTruncated)) throw InvalidPage();
        ulong last = 0;
        foreach (var range in content.Ranges)
        {
            if (range.Start >= range.End || range.Start < last || range.End > file.FileLength) throw InvalidPage();
            last = range.End;
        }

        // The engine orders chunks by their best match, so chunks only must not overlap; their order is the engine's.
        var bytes = 0UL;
        foreach (var chunk in content.Chunks)
        {
            var length = (ulong)Encoding.UTF8.GetByteCount(chunk.Content);
            if (chunk.Range is null || chunk.Range.Start >= chunk.Range.End
                || chunk.Range.End > file.FileLength || chunk.Range.End - chunk.Range.Start != length
                || chunk.StartLine > chunk.EndLine || chunk.Highlights.Count > content.Ranges.Count) throw InvalidPage();
            bytes = checked(bytes + length);
            var encoded = Encoding.UTF8.GetBytes(chunk.Content);
            ulong end = 0;
            foreach (var highlight in chunk.Highlights)
            {
                if (highlight.Start >= highlight.End || highlight.Start < end || highlight.End > length
                    || !Boundary(encoded, highlight.Start) || !Boundary(encoded, highlight.End)
                    || !content.Ranges.Any(r => Math.Max(r.Start, chunk.Range.Start) == chunk.Range.Start + highlight.Start
                        && Math.Min(r.End, chunk.Range.End) == chunk.Range.Start + highlight.End)) throw InvalidPage();
                end = highlight.End;
            }
        }

        if (bytes > _options.SnippetBytes) throw InvalidPage();
        last = 0;
        foreach (var range in content.Chunks.Select(chunk => chunk.Range).OrderBy(range => range.Start))
        {
            if (range.Start < last) throw InvalidPage();
            last = range.End;
        }

        static bool Boundary(byte[] text, ulong offset) => offset == (ulong)text.Length || (text[(int)offset] & 0xc0) != 0x80;
    }

    private static bool EndsAt(ByteString? at, ByteString? frontier) =>
        at is null ? frontier is null : frontier is not null && SearchRankComparer.Instance.Compare(at, frontier) == 0;

    private void Omit(ByteString rank)
    {
        // Keep a strict rank prefix under byte pressure. A smaller low-ranked hit must not leap over an omitted larger, better hit.
        if (_cutoff is null || SearchRankComparer.Instance.Compare(rank, _cutoff) < 0) _cutoff = rank;
    }

    private static OperationFailure InvalidPage() => new(FailureCode.Unavailable, "The engine returned inconsistent search page metadata.");
    private sealed class Winner
    {
        public required Guid GroupId { get; init; }
        public required SearchResult Hit { get; init; }
        public required ByteString Position { get; init; }
        public required int Bytes { get; init; }
    }
    private sealed class Contribution
    {
        public required SearchExecutionGroup Group { get; init; }
        public bool Available { get; init; } = true;
        public SearchCallFailure Failure { get; init; }
        public bool Partial { get; init; }
        // Where the group's page ends: results after it are not on the page; null when the group has no further result.
        public ByteString? Frontier { get; init; }
        public int RemainingHits;
        public bool OutputTruncated { get; init; }
        public ExecutionSummary Execution { get; init; } = new();
    }
}
