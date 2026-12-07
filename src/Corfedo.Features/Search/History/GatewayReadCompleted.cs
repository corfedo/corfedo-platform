using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Configuration;
using Corfedo.Contracts.Search;
using System.Diagnostics.Metrics;
using Corfedo.Contracts.Execution;
using Microsoft.Extensions.Logging;

namespace Corfedo.Features.Search.History;

public enum GatewayReadCompletedKind { Search, File, FileSymbols, DirectoryTree, SourceChunks, SymbolLookup, Usages }
public enum GatewayReadCompletedOutcome { Success, Partial, Unavailable, Invalid, Cancelled, Failed }
[Flags]
public enum GatewaySearchScopeFeatures { None = 0, Repositories = 1, Exclusions = 2, Contexts = 4, Directory = 8, Projections = 16 }
// How a search's module ranking rounds ended. None: the search's plan does not run the rounds (SearchExecutionPlan.RunsRankingRounds), or
// the search ended before the execution of its plan began, as when the flow fails between planning and the executor call. Unfinished: the
// execution of a plan that runs the rounds began and the search ended before the rounds did. Ranked: the groups that search got a supplied
// ranking, the empty one of a query without module text included. PartsDiffered: the groups search without a supplied ranking because their
// statistics parts differ. FewerThanTwoGroups: fewer than two groups remained in the ranking corpus, so the one left, if any, searches
// without a supplied ranking. RankRejected: an engine node rejected a rank request as invalid, so the rank round ended and the groups left
// in the ranking corpus search without a supplied ranking.
public enum GatewayRankingRoundsOutcome { None, Unfinished, Ranked, PartsDiffered, FewerThanTwoGroups, RankRejected }

public sealed record GatewayReadCompletedOptions : ISettings
{
    public static string Section => "Search:ReadEvents";

    public long MaximumRetainedBytes { get; init; } = 16L * 1024 * 1024;
    public void Validate()
    {
        if (MaximumRetainedBytes is < 4096 or > 1024L * 1024 * 1024)
            throw new InvalidOperationException("Gateway read events require a retained-byte budget between 4 KiB and 1 GiB.");
    }
}

// Local-only observability contains query intent and trusted provenance, never result content.
public sealed record GatewayReadCompleted
{
    public required GatewayReadCompletedKind Kind { get; init; }
    public required Guid ActorId { get; init; }
    public required Guid TenantId { get; init; }
    // The actor's access episode at the read's admission; null for a read that was not admitted. Only a current episode records history.
    public required AccessStamp? Access { get; init; }
    public required InvocationProvenance Provenance { get; init; }
    // The search text and scope a search read records in private history; null for other reads.
    public required SearchHistoryInput? Search { get; init; }
    public required bool FirstPage { get; init; }
    public required bool Preview { get; init; }
    public required SearchHistoryRecording History { get; init; }
    public required GatewayReadCompletedOutcome Outcome { get; init; }
    public required long ResultCount { get; init; }
    public bool ResultCountLowerBound { get; init; }
    public long? RepositoryId { get; init; }
    public int RepositoriesSearched { get; init; }
    public GatewaySearchScopeFeatures ScopeFeatures { get; init; }
    // How the search's module ranking rounds ended, also when the search failed: Unfinished when it failed during the rounds, how they
    // ended when it failed after them. Other reads report None.
    public GatewayRankingRoundsOutcome RankingRoundsOutcome { get; init; }
    public required TimeSpan Duration { get; init; }
    internal GatewayReadCompletedPublisher.Reservation? Retention { get; init; }
    public bool RecordsHistory => Search is not null && Access is { } access && access.TenantId == TenantId && access.ActorId == ActorId
        && Kind == GatewayReadCompletedKind.Search && Provenance.Channel == InvocationChannel.Browser
        && Provenance.RunId is null && FirstPage && !Preview && History == SearchHistoryRecording.ExplicitSubmission
        && Outcome is GatewayReadCompletedOutcome.Success or GatewayReadCompletedOutcome.Partial;
    public override string ToString() => "GatewayReadCompleted";
}

/// <summary>Bounds every event queued or being recorded; the queue itself is unbounded (<see cref="GatewayReadCompletedQueue"/>).</summary>
public sealed class GatewayReadCompletedPublisher : IDisposable
{
    private readonly GatewayReadCompletedOptions _options;
    private readonly ILogger<GatewayReadCompletedPublisher> _logger;
    private readonly Meter _meter = new("Corfedo.Gateway.ReadCompleted");
    private readonly Counter<long> _drops;
    private readonly Counter<long> _failures;
    private long _reserved;
    private long _dropped;
    private long _failed;
    public long ReservedBytes => Interlocked.Read(ref _reserved);
    public long DroppedEvents => Interlocked.Read(ref _dropped);
    public long FailedBatches => Interlocked.Read(ref _failed);

    public GatewayReadCompletedPublisher(GatewayReadCompletedOptions options, ILogger<GatewayReadCompletedPublisher> logger)
    {
        options.Validate();
        _options = options;
        _logger = logger;
        _drops = _meter.CreateCounter<long>("corfedo.gateway.read_completed.dropped");
        _failures = _meter.CreateCounter<long>("corfedo.gateway.read_completed.failed_batches");
        _meter.CreateObservableGauge("corfedo.gateway.read_completed.reserved_bytes", () => ReservedBytes, "By");
    }

    // Estimate copied arrays/UTF-16 strings and reserve fixed overhead for the event and its batch references.
    public static long EstimateBytes(InvocationAuthority authority, SearchHistoryInput? input) => checked(4096L
        + 2L * ((input?.Query.Length ?? 0) + (input?.Scope.Directory?.Prefix.Length ?? 0)
            + (authority.Provenance.UserAgent?.Length ?? 0) + (authority.Provenance.ClientName?.Length ?? 0) + (authority.Provenance.ClientVersion?.Length ?? 0)
            + (authority.Provenance.NetworkAddress?.Length ?? 0))
        + 8L * ((input?.Scope.RepositoryIds?.Count ?? 0) + (input?.Scope.ExcludedRepositoryIds.Count ?? 0))
        + 16L * (input?.Scope.ContextIds?.Count ?? 0));

    public void Publish(GatewayReadCompletedQueue queue, GatewayReadCompletedKind kind, InvocationAuthority authority, AccessStamp? access, SearchHistoryInput? input,
        bool firstPage, bool preview, SearchHistoryRecording history, GatewayReadCompletedOutcome outcome, long resultCount, TimeSpan duration,
        GatewayRankingRoundsOutcome rankingRoundsOutcome, bool resultCountLowerBound = false, int repositoriesSearched = 0,
        GatewaySearchScopeFeatures scopeFeatures = GatewaySearchScopeFeatures.None, long? repositoryId = null)
    {
        long bytes;
        // Invalid bounded input is counted separately from capacity and transport faults; no user data enters metric tags.
        try
        {
            authority.Validate();
            input?.Validate(recording: false);
            if (kind == GatewayReadCompletedKind.Search && (input is null || repositoryId is not null)
                || kind != GatewayReadCompletedKind.Search && input is not null
                || kind != GatewayReadCompletedKind.Search && rankingRoundsOutcome != GatewayRankingRoundsOutcome.None
                // Addressed reads carry the repository once its name resolved; a read rejected before that has none.
                || ((kind is GatewayReadCompletedKind.File or GatewayReadCompletedKind.FileSymbols or GatewayReadCompletedKind.DirectoryTree
                    or GatewayReadCompletedKind.SourceChunks) && repositoryId <= 0)
                || !Enum.IsDefined(kind) || !Enum.IsDefined(outcome) || !Enum.IsDefined(history) || !Enum.IsDefined(rankingRoundsOutcome)
                || resultCount < 0 || duration < TimeSpan.Zero
                || repositoriesSearched is < 0 or > CodeReadLimits.MaximumRepositories || ((int)scopeFeatures & ~31) != 0)
                throw new InvalidOperationException("Invalid read event metadata.");
            bytes = EstimateBytes(authority, input);
        }
        catch (Exception)
        {
            Drop("invalid");
            return;
        }
        Reservation? reservation = null;
        try
        {
            while (true)
            {
                var current = ReservedBytes;
                if (bytes > _options.MaximumRetainedBytes - current)
                {
                    Drop("budget");
                    return;
                }
                if (Interlocked.CompareExchange(ref _reserved, current + bytes, current) == current) break;
            }
            reservation = new(this, bytes);
            // Copy only after admission, so rejected events do not allocate retained scope arrays.
            var selection = input?.Scope;
            var message = new GatewayReadCompleted
            {
                Kind = kind,
                ActorId = authority.ActorId,
                TenantId = authority.TenantId,
                Access = access,
                Provenance = authority.Provenance with { },
                Search = input is null ? null : input with { Scope = selection! with
                {
                    RepositoryIds = selection!.RepositoryIds?.ToArray(), ContextIds = selection.ContextIds?.ToArray(),
                    ExcludedRepositoryIds = selection.ExcludedRepositoryIds.ToArray(), Directory = selection.Directory is null ? null : selection.Directory with { }
                } }, FirstPage = firstPage, Preview = preview, History = history, Outcome = outcome,
                ResultCount = resultCount, ResultCountLowerBound = resultCountLowerBound, RepositoriesSearched = repositoriesSearched,
                ScopeFeatures = scopeFeatures, RankingRoundsOutcome = rankingRoundsOutcome, RepositoryId = repositoryId, Duration = duration, Retention = reservation
            };
            if (!queue.TryWrite(message))
            {
                reservation.Dispose();
                Drop("publish_failed");
            }
        }
        catch (Exception)
        {
            reservation?.Dispose();
            Drop("publish_failed");
        }
    }
    private void Drop(string reason)
    {
        Interlocked.Increment(ref _dropped);
        _drops.Add(1, new KeyValuePair<string, object?>("reason", reason));
    }
    public void BatchFailed(Exception error)
    {
        Interlocked.Increment(ref _failed);
        _failures.Add(1);
        // Exception text may contain query parameters; log only its type, never query intent or result content.
        _logger.BatchFailed(error.GetType().Name);
    }
    public void Dispose() => _meter.Dispose();

    internal sealed class Reservation(GatewayReadCompletedPublisher owner, long bytes) : IDisposable
    {
        private GatewayReadCompletedPublisher? _owner = owner;
        public void Dispose()
        {
            var current = Interlocked.Exchange(ref _owner, null);
            if (current is not null) Interlocked.Add(ref current._reserved, -bytes);
        }
    }
}

internal static partial class GatewayReadCompletedLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Gateway read event batch failed ({FailureType}).")]
    internal static partial void BatchFailed(this ILogger logger, string failureType);
}
