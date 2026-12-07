using System.Diagnostics;
using System.Runtime.CompilerServices;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Features.Search.Diagnostics;
using Corfedo.Features.Search.State;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Security;
using Corfedo.Features.Search.Engine;
using Google.Protobuf;
using Corfedo.Features.Search.History;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.Scope;

namespace Corfedo.Features.Search.Execution;

internal sealed record SearchFlowRequest
{
    // Search, or Usages for a usage search, whose read event has no history.
    public GatewayReadCompletedKind Kind { get; init; } = GatewayReadCompletedKind.Search;
    // The submitted search text for history and activity; null for a usage search.
    public string? Text { get; init; }
    public SearchScope? Scope { get; init; }
    public required CodeSearchOptions Options { get; init; }
    public string? Continuation { get; init; }
    public SearchHistoryRecording History { get; init; }
}

/// <summary>What an operation contributes after parsing its input: scope qualifiers, its continuation and how it executes.</summary>
internal sealed record SearchFlowPlan
{
    public IReadOnlyList<ScopeClause> Qualifiers { get; init; } = [];
    // The request options with the page size and deadline the text's count: and timeout: set; null keeps the request's.
    public CodeSearchOptions? Options { get; init; }
    // The requested result type; select:repo projects file matches to their repositories.
    public CodeResultType ResultType { get; init; } = CodeResultType.File;
    public bool SelectRepository { get; init; }
    public CodeCaseMode CaseMode { get; init; }
    public required ReadContinuationKind ContinuationKind { get; init; }
    // Engine searches: the strategy for the effective options.
    public Func<SearchOptions, SearchStrategy>? Strategy { get; init; }
    // A page the Gateway serves from the prepared read without engine calls, with the unsigned continuation of its next page.
    public Func<PreparedCodeRead, ReadContinuation?, SearchOptions, (CodeSearchPage Page, ReadContinuation? Next)>? Local { get; init; }
    // An operation with its own admission and execution: it takes the validated previous continuation and returns its page with the
    // unsigned continuation of its next page.
    public Func<ReadContinuation?, CancellationToken, Task<(CodeSearchPage Page, ReadContinuation? Next)>>? Direct { get; init; }
}

/// <summary>
/// The flow SearchCodeRequest and FindCodeUsagesRequest share: admission, preparation, planning, execution, completion, mapping and the read event.
/// The operation parses its input and supplies the strategy; the flow holds no operation-specific decisions.
/// </summary>
public sealed class SearchFlow(CodeReads reads, ReadAuthority authority, ICurrentActor caller, ReadExecutionOptions limits,
    ReadAdmission admission, ReplicaSelector selector, SearchExecutor executor, SearchCompletion completion,
    GatewayContinuationTokens tokens, ChangeFeedClock clock, GatewayReadEvents events)
{
    // The parser receives the frozen scope and options.
    internal async ValueTask<CodeSearchPage> RunAsync(SearchFlowRequest request, Func<SearchScope?, CodeSearchOptions, SearchFlowPlan> parse,
        CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var outcome = GatewayReadCompletedOutcome.Failed;
        CodeSearchPage? response = null;
        var repositoriesSearched = 0;
        // The executor's module ranking rounds write how they ended; read in the event also when the execution throws.
        var rankingRounds = new StrongBox<GatewayRankingRoundsOutcome>();
        SelectedSearchScope? selection = null;
        SearchFlowPlan? plan = null;
        try
        {
            var input = request.Options ?? throw Invalid("Search options are required.");
            request = request with { Scope = Freeze(request.Scope), Options = input with { } };
            if (!Enum.IsDefined(request.History)) throw Invalid("Unknown search history option.");
            // The text is parsed before the budget exists, because its count: and timeout: set the page size and the deadline.
            plan = parse(request.Scope, request.Options);
            input = plan.Options ?? request.Options;
            using var budget = new ReadBudget(limits, input.DeadlineMilliseconds, input.MaximumWorkUnits, ct);
            budget.Check();

            if (plan.Direct is { } direct)
            {
                clock.RequireFresh();
                var prior = request.Continuation is { } continuation ? tokens.Validate(continuation, clock.DatabaseNow) : null;
                if (prior is not null && prior.Kind != plan.ContinuationKind) throw Invalid("The continuation belongs to another read operation.");
                var (page, next) = await direct(prior, budget.Token);
                if (prior?.ExpiresAt <= clock.DatabaseNow)
                {
                    throw new OperationFailure(FailureCode.ContinuationExpired, "The search continuation has expired. Start a new request.");
                }

                response = page with { Continuation = next is null ? null : tokens.Create(next) };
                repositoriesSearched = response.Coverage.Total;
                outcome = Outcome(response.Status);
                return response;
            }

            var options = EffectiveOptions(input with { ResultType = plan.SelectRepository ? CodeResultType.Repository : plan.ResultType }, limits);
            using var place = await admission.EnterAsync(caller.TenantId, caller.ActorId, budget);
            try
            {
                clock.RequireFresh();
                ReadContinuation? previous = null;
                if (request.Continuation is { } token)
                {
                    previous = tokens.Validate(token, clock.DatabaseNow);
                    if (previous.Kind != plan.ContinuationKind) throw Invalid("The continuation belongs to another read operation.");
                }

                var strategy = plan.Strategy?.Invoke(options);
                ByteString? searchAfter = null;
                if (previous is not null && strategy is not null)
                {
                    // A position of another key layout comes from a read of another engine version or projection, which cannot continue,
                    // whatever the scope resolves to.
                    searchAfter = ByteString.CopyFrom(previous.Position);
                    if (!strategy.Continues(searchAfter))
                    {
                        throw new OperationFailure(FailureCode.ContinuationExpired, "The search continuation has expired. Start a new request.");
                    }
                }

                var original = await reads.PrepareAsync(new PrepareCodeRead { Scope = request.Scope, Qualifiers = plan.Qualifiers }, budget.Token);
                if (original.Repositories.Count == 0)
                {
                    // A scope that matches no authorized repository has nothing to search; the page reports its ignored entries.
                    selection = original.Selection;
                    response = new()
                    {
                        Status = CodeSearchStatus.Complete,
                        ResultType = plan.SelectRepository ? CodeResultType.Repository : plan.ResultType,
                        Scope = selection!.Summary(),
                        RepositoryTable = SearchRepositoryTable.Build(selection, []),
                    };
                    outcome = Outcome(response.Status);
                    return response;
                }

                if (plan.Local is { } local)
                {
                    selection = original.Selection;
                    var (page, next) = local(original with { IsContinuation = previous is not null }, previous, options);
                    if (previous?.ExpiresAt <= clock.DatabaseNow)
                    {
                        throw new OperationFailure(FailureCode.ContinuationExpired, "The search continuation has expired. Start a new request.");
                    }

                    response = page with { Continuation = next is null ? null : tokens.Create(next) };
                    outcome = Outcome(response.Status);
                    return response;
                }

                original = original with { IsContinuation = previous is not null };
                if (strategy is null) throw new InvalidOperationException("An engine search plan requires a strategy.");
                if (previous is not null) SearchIntent.RequireMatch(previous.IntentHash, strategy.Intent);
                var groups = SearchExecutionGroups.Create(original, selector, budget, strategy);
                selection = original.Selection;
                var diagnostics = input.IncludeDiagnostics && await authority.DiagnosticsAllowedAsync(budget.Token);
                if (diagnostics) groups = groups.WithDiagnostics();

                var prepared = Stopwatch.GetTimestamp();
                using var execution = await executor.ExecuteAsync(groups, original, CodeReadLimits.MaximumHitBytes, budget, place, searchAfter,
                    rankingRounds);
                var executed = Stopwatch.GetTimestamp();
                var completed = await completion.CompleteAsync(execution, groups, original, budget, previous);
                selection = completed.Read.Selection;
                repositoriesSearched = completed.RepositoriesSearched;
                response = SearchCodeResult.Map(completed, groups);
                var finished = Stopwatch.GetTimestamp();
                if (diagnostics)
                {
                    response = response with
                    {
                        Diagnostics = new()
                        {
                            Phases = new()
                            {
                                PrepareUs = SearchAttemptClock.Microseconds(started, prepared),
                                ExecuteUs = SearchAttemptClock.Microseconds(prepared, executed),
                                CompleteUs = SearchAttemptClock.Microseconds(executed, finished),
                                TotalUs = SearchAttemptClock.Microseconds(started, finished),
                            },
                            Groups = execution.Groups,
                        },
                    };
                }

                budget.Check();
                outcome = Outcome(response.Status);
                return response;
            }
            catch (OperationCanceledException)
            {
                budget.Check();
                throw;
            }
        }
        catch (OperationCanceledException)
        {
            outcome = GatewayReadCompletedOutcome.Cancelled;
            throw;
        }
        catch (OperationFailure error) when (error.Code == FailureCode.InvalidArgument)
        {
            outcome = GatewayReadCompletedOutcome.Invalid;
            throw;
        }
        finally
        {
            // Bounded failure input is observability only. Resolved identities are copied for private history; no content or engine
            // cursor enters the event.
            var history = request.Kind != GatewayReadCompletedKind.Search || request.Text is not { } text ? null : new SearchHistoryInput
            {
                Query = text[..Math.Min(text.Length, CodeReadLimits.MaximumQueryTextLength)],
                CaseMode = plan?.CaseMode ?? CodeCaseMode.No,
                ResultType = plan?.ResultType ?? request.Options?.ResultType ?? CodeResultType.File,
                Scope = new()
                {
                    RepositoryIds = request.Scope?.Repositories is null ? null : selection?.View.Included.Select(x => x.RepositoryId).ToArray(),
                    ExcludedRepositoryIds = selection?.View.Excluded.Select(x => x.RepositoryId).ToArray() ?? [],
                    ContextIds = request.Scope?.ContextIds is null ? null : selection?.Contexts.Select(x => x.ContextId).ToArray(),
                    Directory = selection?.Directory,
                },
            };


            // The event counts the hits a page delivers; a page that is not complete may have missed some.
            events.Publish(request.Kind, history, request.Continuation is null, false, request.History, outcome, response?.Results.Count ?? 0,
                Stopwatch.GetElapsedTime(started), response?.Status != CodeSearchStatus.Complete, repositoriesSearched,
                ScopeFeatures(request.Scope, plan?.Qualifiers ?? []), rankingRoundsOutcome: rankingRounds.Value);
        }
    }

    private static GatewayReadCompletedOutcome Outcome(CodeSearchStatus status) => status switch
    {
        CodeSearchStatus.Complete => GatewayReadCompletedOutcome.Success,
        CodeSearchStatus.Partial => GatewayReadCompletedOutcome.Partial,
        _ => GatewayReadCompletedOutcome.Unavailable,
    };

    // The engine projection: file matches, file names (type:path) or repositories containing matches (select:repo).
    internal static SearchOptions EffectiveOptions(CodeSearchOptions request, ReadExecutionOptions limits)
    {
        // A hit carries at most 256 match ranges.
        if ((request.ResultType is { } projection && (!Enum.IsDefined(projection) || projection == CodeResultType.Symbol))
            || request.MaxRangesPerHit is < 1 or > 256)
        {
            throw Invalid("Invalid result type or range cap.");
        }

        if (request.PageSize is < 1 or > CodeReadLimits.MaximumPageSize || request.SnippetBytes is < 0 or > CodeReadLimits.MaximumSnippetBytes
            || request.SymbolSnippetBytes is < 0 or > CodeReadLimits.MaximumSnippetBytes
            || request.MaximumFileBytes is < 1 or > CodeReadLimits.MaximumFileBytes)
        {
            throw Invalid("Search options exceed the published engine limits.");
        }

        // Defaults: 32 ranges per hit, 20 hits per page and 512-byte snippets.
        return new()
        {
            ResultType = request.ResultType switch
            {
                CodeResultType.Path => SearchResultType.FileName,
                CodeResultType.Repository => SearchResultType.Repository,
                _ => SearchResultType.FileMatch,
            },
            MaxRangesPerHit = (uint)(request.MaxRangesPerHit ?? 32),
            PageSize = (uint)Math.Min(request.PageSize ?? 20, limits.MaximumPageSize),
            SnippetBytes = (uint)Math.Min(request.SnippetBytes ?? 512, limits.MaximumSnippetBytes),
            MaxFileBytes = (uint)Math.Min(request.MaximumFileBytes ?? CodeReadLimits.MaximumFileBytes, limits.MaximumFileBytes),
        };
    }

    // Local callers own their input arrays. Copy bounded scope before queueing so concurrent mutation cannot change an admitted query or its hash.
    internal static SearchScope? Freeze(SearchScope? scope)
    {
        if (scope is null) return null;
        // 10032 is the 10000 repository IDs plus 32 name, glob or regex selectors that SearchScopeResolution allows.
        if (scope.Repositories?.Count > 10032 || scope.ExcludedRepositories is null || scope.ExcludedRepositories.Count > 10032
            || scope.ContextIds?.Count > 32)
        {
            throw Invalid("Search scope exceeds its selector limits.");
        }

        return scope with
        {
            Repositories = scope.Repositories?.ToArray(),
            ExcludedRepositories = scope.ExcludedRepositories.ToArray(),
            ContextIds = scope.ContextIds?.ToArray(),
            Directory = scope.Directory is null ? null : scope.Directory with { },
        };
    }

    private static GatewaySearchScopeFeatures ScopeFeatures(SearchScope? scope, IReadOnlyList<ScopeClause> clauses) =>
        ScopeFeatures(scope, ScopeClause.Leaves(clauses));

    private static GatewaySearchScopeFeatures ScopeFeatures(SearchScope? scope, IReadOnlyList<CodeScopeQualifier> qualifiers) =>
        (scope?.Repositories is not null
            || qualifiers.Any(x => (x is RepositoryScopeQualifier or OrganizationScopeQualifier or RepositoryMetadataScopeQualifier) && !x.Excluded)
            ? GatewaySearchScopeFeatures.Repositories : 0)
        | (scope?.ExcludedRepositories?.Count > 0 || qualifiers.Any(x => x.Excluded) ? GatewaySearchScopeFeatures.Exclusions : 0)
        | (scope?.ContextIds is not null || qualifiers.Any(x => x is ContextScopeQualifier { Excluded: false }) ? GatewaySearchScopeFeatures.Contexts : 0)
        | (scope?.Directory is not null ? GatewaySearchScopeFeatures.Directory : 0)
        | (qualifiers.Any(x => x is DependencyScopeQualifier or AdvisoryScopeQualifier) ? GatewaySearchScopeFeatures.Projections : 0);

    private static OperationFailure Invalid(string message) => new(FailureCode.InvalidArgument, message);
}
