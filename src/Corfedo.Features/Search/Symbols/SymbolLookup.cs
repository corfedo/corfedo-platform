using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Grpc.Core;
using Corfedo.Features.Engine;
using Corfedo.Features.Search.Engine;
using Corfedo.Runtime.Security;
using Google.Protobuf;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.Scope;

namespace Corfedo.Features.Search.Symbols;

/// <summary>
/// A page of a type:symbol search: the lookup's page, the declarations it matches in its whole scope and the unsigned continuation of
/// its next page.
/// </summary>
internal sealed record SymbolLookupResult
{
    public required LookupCodeSymbolsResponse Response { get; init; }
    public required CodeDeclarationTotals Totals { get; init; }
    public ReadContinuation? Next { get; init; }
}

/// <summary>An execution group's declaration totals: those of its page, null when it has none, and whether its lookup completed.</summary>
internal sealed record SymbolGroupTotals
{
    public required SearchExecutionGroup Group { get; init; }
    public DeclarationTotals? Totals { get; init; }
    public bool Complete { get; init; }
}

/// <summary>
/// Declaration lookup over the execution groups. Every group's engine lookup returns the hits after the request's position by their order
/// keys. The groups' hits are kept until access is confirmed; the page holds the first page size of those in repositories the caller
/// still reads, up to the last hit of any group with more hits that keeps a repository, which has returned every hit up to it. A
/// type:symbol search continues from the order key of the page's last delivered hit, or from the request's position when it delivers
/// none, when more hits follow and no group that answered was stopped by the deadline, the work limit, cancellation or the response
/// size; a group that is unavailable does not hold the continuation, so the next page goes on past the hits it may have. Every page sums
/// the groups' declaration totals of the whole scope (see <see cref="Totals"/>).
/// </summary>
public sealed class SymbolLookup(CodeReads reads, ReadExecutionOptions limits, ReadAdmission admission,
    ReplicaSelector selector, EngineConnections connections, SymbolHydration hydration, ICurrentActor caller)
{
    // The first page of a lookup, which has no continuation.
    public async Task<LookupCodeSymbolsResponse> ExecuteAsync(LookupCodeSymbolsRequest request, CancellationToken ct,
        IReadOnlyList<ScopeClause>? qualifiers = null) =>
        (await PageAsync(request, null, ct, qualifiers)).Response;

    // A search's type:symbol adds query scope qualifiers, a file: path regex, which cannot be combined with a directory scope, a
    // language and name words, which replace the request's name matcher. A previous continuation, validated and of the search kind,
    // is checked against the lookup's intent and continues after its order key.
    internal async Task<SymbolLookupResult> PageAsync(LookupCodeSymbolsRequest request, ReadContinuation? previous, CancellationToken ct,
        IReadOnlyList<ScopeClause>? qualifiers = null, string? pathRegex = null, string? language = null, NameWords? words = null)
    {
        var input = request.Options ?? throw Invalid();
        if (input.ResultType is not null || input.MaxRangesPerHit is not null || input.SymbolSnippetBytes is not null) throw Invalid();

        using var budget = new ReadBudget(limits, input.DeadlineMilliseconds, input.MaximumWorkUnits, ct);
        var scope = SearchFlow.Freeze(request.Scope);
        var name = Matcher(request);
        if (words is not null)
        {
            // At most 16 name words of at most 1 KiB each.
            if (words.Words.Count is 0 or > 16 || words.Words.Any(x => x.Length == 0 || Encoding.UTF8.GetByteCount(x) > 1024)) throw Invalid();
            name = new() { Words = words.Clone() };
        }

        if (language is not null && (language.Length == 0 || Encoding.UTF8.GetByteCount(language) > 1024)) throw Invalid();
        var options = SearchFlow.EffectiveOptions(input, limits);
        var path = SearchScopeResolution.DirectoryFilter(scope?.Directory)?.Text;
        if (pathRegex is not null)
        {
            if (path is not null)
            {
                throw new OperationFailure(FailureCode.InvalidArgument,
                    "A file: filter cannot be combined with a directory scope for symbol results.");
            }

            // Path regexes are bounded at 256 bytes.
            if (Encoding.UTF8.GetByteCount(pathRegex) > 256) throw Invalid();
            path = pathRegex;
        }

        var template = new SymbolLookupRequest { Name = name.Clone(), PageSize = options.PageSize, MaxFileBytes = options.MaxFileBytes };
        if (request.Kind is { } requestedKind) template.Kind = (SymbolKind)requestedKind;
        if (path is not null) template.PathRegex = path;
        if (language is not null) template.Language = language;
        var intent = SearchIntent.SymbolsHash(template, options, scope, qualifiers ?? []);

        ByteString? after = null;
        if (previous is not null)
        {
            // A key of another layout comes from a read of another projection or engine version, which cannot continue.
            if (previous.Position is not { Length: 29 } || previous.Position[0] != DeclarationProjection)
                throw new OperationFailure(FailureCode.ContinuationExpired, "The search continuation has expired. Start a new request.");
            SearchIntent.RequireMatch(previous.IntentHash, intent);
            after = ByteString.CopyFrom(previous.Position);
        }

        using var place = await admission.EnterAsync(caller.TenantId, caller.ActorId, budget);
        var attempts = new List<LookupAttempt>();
        try
        {
            var read = await reads.PrepareAsync(new() { Scope = scope, Qualifiers = qualifiers }, budget.Token);
            // A scope that matches no authorized repository has nothing to look up.
            if (read.Repositories.Count == 0)
            {
                return new()
                {
                    Response = new()
                    {
                        Status = CodeSearchStatus.Complete,
                        Scope = read.Selection!.Summary(),
                        RepositoryTable = SearchRepositoryTable.Build(read.Selection, []),
                    },
                    Totals = new() { Complete = true },
                };
            }

            var groups = SearchExecutionGroups.Groups(read, selector, budget);
            var hits = new SortedSet<SymbolLookupHit>(Comparer<SymbolLookupHit>.Create(Compare));
            // The groups with more hits than their page, with the order key of their page's last hit.
            var frontiers = new List<(SearchExecutionGroup Group, ByteString Last)>();
            var summary = new ExecutionSummary();
            var states = new Dictionary<Guid, SearchGroupProgress>();
            var totals = new Dictionary<Guid, DeclarationTotals>();
            for (var offset = 0; offset < groups.Count; offset += limits.ConcurrentGroups)
            {
                budget.Check();
                var wave = groups.Skip(offset).Take(limits.ConcurrentGroups).ToArray();
                var share = budget.RemainingWorkUnits / (ulong)(groups.Count - offset);
                if (share == 0)
                {
                    foreach (var group in wave)
                    {
                        states.Add(group.Id, new()
                        {
                            GroupId = group.Id,
                            State = SearchGroupState.Partial,
                            PartialReasons = [PartialReason.WorkLimit],
                        });
                    }

                    continue;
                }

                var allocations = new List<ReadBudget.WorkAllocation>();
                try
                {
                    foreach (var group in wave) allocations.Add(budget.Allocate(share));
                }
                catch
                {
                    foreach (var allocation in allocations) allocation.Account(0);
                    throw;
                }

                var tasks = wave.Select((group, index) => CallAsync(group, read, template, after, budget, place, allocations[index])).ToArray();
                LookupAttempt[] results;
                try
                {
                    results = await Task.WhenAll(tasks);
                }
                catch
                {
                    foreach (var task in tasks) if (task.IsCompletedSuccessfully) task.Result.Dispose();
                    throw;
                }

                attempts.AddRange(results);
                // A name matcher or path regex the engine does not run fails the lookup like a parse error, with no page.
                if (results.FirstOrDefault(x => x.InvalidQuery is not null)?.InvalidQuery is { } invalid) throw CodeQueryParser.NotRun(invalid);

                foreach (var attempt in results)
                {
                    if (attempt.Read is { } refreshed) read = Intersect(read, refreshed);
                    if (attempt.Page is not { } page)
                    {
                        states.Add(attempt.Group.Id, new()
                        {
                            GroupId = attempt.Group.Id,
                            State = SearchGroupState.Unavailable,
                            Failure = attempt.Failure,
                        });
                        continue;
                    }

                    var complete = page.Execution.PartialReasons.Count == 0;
                    totals.Add(attempt.Group.Id, page.Totals);
                    states.Add(attempt.Group.Id, new()
                    {
                        GroupId = attempt.Group.Id,
                        State = complete ? SearchGroupState.CompleteExhausted : SearchGroupState.Partial,
                        PartialReasons = page.Execution.PartialReasons.ToArray(),
                    });

                    summary.WorkUnits = checked(summary.WorkUnits + page.Execution.WorkUnits);
                    summary.ArtifactsExamined = checked(summary.ArtifactsExamined + page.Execution.ArtifactsExamined);
                    foreach (var reason in page.Execution.PartialReasons)
                    {
                        if (!summary.PartialReasons.Contains(reason)) summary.PartialReasons.Add(reason);
                    }

                    if (page.HasMore) frontiers.Add((attempt.Group, page.Hits[^1].Order));
                    foreach (var hit in page.Hits)
                    {
                        if (!hits.Add(hit.Clone())) throw Inconsistent();
                    }

                    attempt.Page = null;
                }
            }

            read = Intersect(read, await reads.ConfirmAsync(new() { Snapshot = read, AllowScopeReduction = true }, budget.Token));
            foreach (var attempt in attempts) attempt.Confirm(read);
            var allowed = read.Repositories.Select(x => (ulong)x.RepositoryId).ToHashSet();

            // A group whose every repository was lost holds no frontier; one that keeps a repository bounds the page at its last hit.
            var frontier = frontiers.Where(x => x.Group.Builds.Any(b => allowed.Contains((ulong)b.RepositoryId))).Select(x => x.Last)
                .Order(SearchRankComparer.Instance).FirstOrDefault();
            var authorized = hits.Where(x => allowed.Contains(x.Target.File.RepositoryId)
                && (frontier is null || SearchRankComparer.Instance.Compare(x.Order, frontier) <= 0)).ToArray();
            var winners = authorized.Take(checked((int)options.PageSize)).ToArray();
            var hasMore = frontier is not null || authorized.Length > winners.Length;

            var targets = winners.Select(x => x.Target.Clone()).ToArray();
            var hydrated = await hydration.ExecuteAsync(groups, targets, read, options.SnippetBytes, budget, place);
            read = Intersect(read, await reads.ConfirmAsync(new() { Snapshot = hydrated.Read, AllowScopeReduction = true }, budget.Token));
            var routes = read.Repositories.ToDictionary(x => x.RepositoryId);
            var matches = hydrated.Matches.Where(x => routes.ContainsKey(x.Source.RepositoryId))
                .Select(x => routes[x.Source.RepositoryId].Shards.Count != 0 ? x
                    : x with { Status = CodeReadStatus.Unavailable, Path = null, Snippet = null, Symbol = null }).ToArray();

            var memberships = groups.SelectMany(g => g.Builds.Select(b => (b.RepositoryId, g.Id))).ToDictionary(x => x.RepositoryId, x => x.Id);
            var incomplete = matches.Where(x => x.Status != CodeReadStatus.Found).Select(x => x.Source.RepositoryId).ToHashSet();
            var names = read.Names();
            var coverage = read.Repositories.Select(route =>
            {
                var state = memberships.TryGetValue(route.RepositoryId, out var id) ? states[id] : null;
                return new CodeSearchCoverage
                {
                    RepositoryId = route.RepositoryId,
                    Repository = names[route.RepositoryId],
                    State = state is null || route.Shards.Count == 0 ? SearchCoverageState.Unavailable
                        : incomplete.Contains(route.RepositoryId) ? SearchCoverageState.Partial : SearchCodeResult.State(state.State),
                    Failure = state is not null ? (SearchCoverageFailure)state.Failure
                        : route.BuildId is null ? SearchCoverageFailure.NotIndexed : SearchCoverageFailure.Unavailable,
                    PartialReasons = read.ScopeReduced ? [] : state?.PartialReasons.Select(x => (SearchPartialReason)x).ToArray() ?? [],
                };
            }).ToArray();

            summary.WorkUnits = checked(summary.WorkUnits + hydrated.Execution.WorkUnits);
            summary.ArtifactsExamined = checked(summary.ArtifactsExamined + hydrated.Execution.ArtifactsExamined);
            foreach (var reason in hydrated.Execution.PartialReasons)
            {
                if (!summary.PartialReasons.Contains(reason)) summary.PartialReasons.Add(reason);
            }

            var status = coverage.All(x => x.State == SearchCoverageState.Unavailable) ? CodeSearchStatus.Unavailable
                : read.ScopeReduced || summary.PartialReasons.Count != 0
                    || coverage.Any(x => x.State is SearchCoverageState.Unavailable or SearchCoverageState.Partial)
                    ? CodeSearchStatus.Partial : CodeSearchStatus.Complete;
            budget.Check();

            // A group that answered and stopped holds the hits after its page unread; a gap (an unavailable artifact, a skipped file)
            // does not stop it.
            var stopped = states.Values.Any(x => x.State != SearchGroupState.Unavailable && x.PartialReasons.Any(Stops));
            // No key of a repository the caller lost is signed: the page continues from its last delivered hit, or from the request's
            // position when it delivers none; a first page without a delivered hit has no continuation.
            var last = winners.LastOrDefault(x => routes.ContainsKey(checked((long)x.Target.File.RepositoryId)))?.Order.ToByteArray()
                ?? previous?.Position;
            var next = hasMore && !stopped && last is not null
                ? ContentContinuation.Next(ReadContinuationKind.Search, intent, last, read, previous) : null;
            var declarations = Totals([.. groups.Select(g => new SymbolGroupTotals
            {
                Group = g,
                Totals = totals.GetValueOrDefault(g.Id),
                Complete = states.GetValueOrDefault(g.Id)?.State == SearchGroupState.CompleteExhausted,
            })], read);

            var exclusions = read.Selection!.Summary().Exclusions.SelectMany(x => x.RepositoryIds);
            return new()
            {
                Response = new()
                {
                    Status = status,
                    Matches = matches,
                    Scope = read.Selection!.Summary(),
                    ScopeReduced = read.ScopeReduced,
                    RepositoryTable = SearchRepositoryTable.Build(read.Selection, matches.Select(x => x.Source.RepositoryId)
                        .Concat(coverage
                            .Where(x => x.State is SearchCoverageState.Partial or SearchCoverageState.Unavailable).Select(x => x.RepositoryId))
                        .Concat(exclusions)
                        .Concat(declarations.Repositories.Select(x => x.RepositoryId))),
                    HasMore = status == CodeSearchStatus.Complete && hasMore,
                    OutputTruncated = summary.PartialReasons.Contains(PartialReason.OutputTruncated),
                    Execution = read.ScopeReduced ? null : new()
                    {
                        WorkUnits = summary.WorkUnits,
                        ArtifactsExamined = summary.ArtifactsExamined,
                        RetainedResults = (ulong)matches.Count(x => x.Status == CodeReadStatus.Found),
                        PartialReasons = summary.PartialReasons.Select(x => (SearchPartialReason)x).ToArray(),
                    },
                    Repositories = coverage.Where(x => x.State is SearchCoverageState.Partial or SearchCoverageState.Unavailable).ToArray(),
                    Coverage = new()
                    {
                        Total = coverage.Length,
                        Complete = coverage.Count(x => x.State is SearchCoverageState.Complete or SearchCoverageState.Continuable),
                        Partial = coverage.Count(x => x.State == SearchCoverageState.Partial),
                        Unavailable = coverage.Count(x => x.State == SearchCoverageState.Unavailable),
                    },
                },
                Totals = declarations,
                Next = next,
            };
        }
        catch (OperationCanceledException)
        {
            budget.Check();
            throw;
        }
        finally
        {
            foreach (var attempt in attempts) attempt.Dispose();
        }
    }

    // The template holds the name, kind, path regex, language and page bounds; scope, builds, position and budget are set per call.
    private async Task<LookupAttempt> CallAsync(SearchExecutionGroup group, PreparedCodeRead read, SymbolLookupRequest template, ByteString? after,
        ReadBudget budget, ReadAdmission.RequestLease admission, ReadBudget.WorkAllocation primary)
    {
        ReadBudget.WorkAllocation? pending = primary;
        var share = primary.Units;
        string? exclude = null;
        try
        {
            // The first call and one retry on another replica.
            for (var retry = 0; retry < 2; retry++)
            {
                using var work = pending;
                pending = null;
                budget.Check();
                var route = selector.Acquire(group.EligibleReplicas(read), exclude);
                if (route is null)
                {
                    work!.Account(0);
                    return new(group, SearchCallFailure.Unavailable);
                }

                var dispatched = false;
                try
                {
                    using var permit = await admission.EnterNodeAsync(route.Node.NodeId);
                    using var connection = connections.Get(route.Node);
                    // The engine's step deadline ends before the call's, so a lookup that stops at it returns its page before the call ends.
                    if (EngineStepDeadline.Milliseconds(budget.Remaining) is not { } deadline)
                    {
                        work!.Account(0);
                        route.Dispose();
                        return new(group, SearchCallFailure.Deadline);
                    }

                    var request = template.Clone();
                    request.Scope = new()
                    {
                        TenantId = EngineGuid.ToBytes(group.TenantId),
                        RepositoryIds = { group.Builds.Select(x => (ulong)x.RepositoryId) },
                    };
                    request.Builds = group.Pins();
                    request.Budget = new() { DeadlineMs = deadline, MaxWorkUnits = work!.Units };
                    if (after is not null) request.After = after;
                    if (request.CalculateSize() > CodeReadLimits.MaximumEngineMessageBytes) throw Invalid();

                    budget.Check();
                    using var call = connection.Channel.Query.LookupSymbolsAsync(request, deadline: DateTime.UtcNow + budget.Remaining,
                        cancellationToken: budget.Token);
                    dispatched = true;
                    var response = await call.ResponseAsync;
                    if (response.ResultCase == SymbolLookupResponse.ResultOneofCase.Page)
                    {
                        Validate(group, request, response.Page);
                        // The hydration of the page's hits follows in the same operation, so a validated page costs the work it reports,
                        // also when it is partial; the rest funds the hydration.
                        work.Account(response.Page.Execution.WorkUnits);
                        return new(group, response.Page, route) { Read = read };
                    }
                    if (response.ResultCase == SymbolLookupResponse.ResultOneofCase.InvalidQuery)
                    {
                        // Every node gives the same answer for the query and does no work for it.
                        work.Account(0);
                        route.Dispose();
                        return new(group, SearchCallFailure.Rejected) { InvalidQuery = response.InvalidQuery.Reason };
                    }

                    if (response.ResultCase != SymbolLookupResponse.ResultOneofCase.MissingBuilds) throw Inconsistent();
                    work.Account(0);
                    exclude = route.Node.NodeId;
                    route.Dispose();
                }
                catch (RpcException error) when (!budget.Token.IsCancellationRequested)
                {
                    route.Failed(error);
                    exclude = route.Node.NodeId;
                    route.Dispose();
                    if (!dispatched) work!.Account(0);
                    if (!ReplicaSelector.IsTransportFailure(error))
                    {
                        return new(group, error.StatusCode switch
                        {
                            StatusCode.InvalidArgument => SearchCallFailure.Rejected,
                            StatusCode.ResourceExhausted => SearchCallFailure.ResourceLimit,
                            StatusCode.DeadlineExceeded => SearchCallFailure.Deadline,
                            StatusCode.Unauthenticated or StatusCode.PermissionDenied => SearchCallFailure.Unauthorized,
                            _ => SearchCallFailure.EngineFailure,
                        });
                    }
                }
                catch
                {
                    route.Dispose();
                    if (!dispatched) work!.Account(0);
                    budget.Check();
                    throw;
                }

                if (retry == 1) break;
                read = Intersect(read, await reads.ConfirmAsync(new() { Snapshot = read, AllowScopeReduction = true }, budget.Token));
                pending = budget.AllocateRemaining(share);
                if (pending is null) break;
            }

            return new(group, SearchCallFailure.Unavailable) { Read = read };
        }
        finally
        {
            pending?.Account(0);
        }
    }

    /// <summary>
    /// The groups' totals added up after access is confirmed: a repository that lost access is in no count, and a group that held one keeps
    /// no language counts, which cannot be told apart by repository. The totals are complete when every repository of the confirmed scope
    /// is in a group whose lookup completed, every group's lookup completed and the scope lost no repository.
    /// </summary>
    internal static CodeDeclarationTotals Totals(IReadOnlyList<SymbolGroupTotals> groups, PreparedCodeRead confirmed)
    {
        var allowed = confirmed.Repositories.Select(x => x.RepositoryId).ToHashSet();
        var members = groups.SelectMany(g => g.Group.Builds.Select(b => (b.RepositoryId, Group: g)))
            .ToDictionary(x => x.RepositoryId, x => x.Group);
        var names = confirmed.Names();

        var languages = new Dictionary<string, ulong>(StringComparer.Ordinal);
        foreach (var group in groups.Where(g => g.Totals is not null && g.Group.Builds.All(b => allowed.Contains(b.RepositoryId))))
        {
            foreach (var entry in group.Totals!.Languages)
            {
                languages[entry.Language] = checked(languages.GetValueOrDefault(entry.Language) + entry.Declarations);
            }
        }

        var repositories = groups.SelectMany(g => g.Totals?.Repositories ?? []).Select(x => (Id: checked((long)x.RepositoryId), x.Declarations))
            .Where(x => allowed.Contains(x.Id)).ToArray();
        return new()
        {
            Declarations = repositories.Aggregate(0UL, (sum, x) => checked(sum + x.Declarations)),
            Repositories = repositories.OrderByDescending(x => x.Declarations).ThenBy(x => x.Id)
                .Select(x => new CodeDeclarationRepository
                {
                    RepositoryId = x.Id,
                    Repository = names[x.Id],
                    Declarations = x.Declarations,
                }).ToArray(),
            Languages = languages.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal)
                .Select(x => new CodeDeclarationLanguage { Language = x.Key, Declarations = x.Value }).ToArray(),
            Complete = !confirmed.ScopeReduced && groups.All(g => g.Complete)
                && confirmed.Repositories.All(r => members.TryGetValue(r.RepositoryId, out var group) && group.Complete)
        };
    }

    internal static SymbolNameMatcher Matcher(LookupCodeSymbolsRequest request)
    {
        // Regex names are bounded at 256 bytes like path regexes, other names at 1 KiB.
        if (!Enum.IsDefined(request.Match) || string.IsNullOrEmpty(request.Name)
            || Encoding.UTF8.GetByteCount(request.Name) > (request.Match == SymbolNameMatch.Regex ? 256 : 1024)
            || (request.Kind is { } kind && !CodeQueryMapping.Declares(kind))) throw Invalid();
        var text = new TextMatcher { Text = request.Name, CaseMode = request.CaseSensitive ? CaseMode.Yes : CaseMode.No };
        return request.Match switch
        {
            SymbolNameMatch.Exact => new() { ExactMatch = text },
            SymbolNameMatch.Contains => new() { Contains = text },
            _ => new() { Regex = text },
        };
    }

    private static void Validate(SearchExecutionGroup group, SymbolLookupRequest request, SymbolLookupPage page)
    {
        if (page.Execution is null || page.Totals is null || page.Execution.WorkUnits > request.Budget.MaxWorkUnits
            || page.Hits.Count > request.PageSize
            || page.CalculateSize() > CodeReadLimits.MaximumHitBytes
            || page.Execution.PartialReasons.Any(x => x == PartialReason.Unspecified || !Enum.IsDefined(x))
            || (page.HasMore && (page.Execution.PartialReasons.Any(Stops) || page.Hits.Count == 0))
            || !Consistent(group, page.Totals)) throw Inconsistent();

        SymbolLookupHit? previous = null;
        foreach (var hit in page.Hits)
        {
            if (!SearchRankComparer.Valid(hit.Order) || hit.Target is not { File: not null, Range: not null, HasSymbolOrdinal: true } target
                || !group.Contains(target.File) || target.Range.Start > target.Range.End || target.Range.End > request.MaxFileBytes
                || (previous is not null && Compare(previous, hit) >= 0)
                || (!request.After.IsEmpty && SearchRankComparer.Instance.Compare(request.After, hit.Order) >= 0)) throw Inconsistent();
            previous = hit;
        }

        // The totals count the declarations the scan matched, so they give a repository at least the page's hits in it; a page the
        // response size stopped is exempt.
        if (!page.Execution.PartialReasons.Contains(PartialReason.OutputTruncated)
            && page.Hits.GroupBy(x => x.Target.File.RepositoryId).Any(hits => (ulong)hits.Count()
                > (page.Totals.Repositories.FirstOrDefault(x => x.RepositoryId == hits.Key)?.Declarations ?? 0))) throw Inconsistent();
    }

    // The reasons that stop a lookup before the hits after its page: a page with one has no has_more. A skipped file or an unavailable
    // artifact is a gap the pages continue past.
    private static bool Stops(PartialReason reason) =>
        reason is PartialReason.Deadline or PartialReason.WorkLimit or PartialReason.Cancelled or PartialReason.OutputTruncated;

    // Declaration order keys start with this projection byte and have 29 bytes.
    private const byte DeclarationProjection = 5;

    // Every declaration is in one repository of the group and in one file language; no entry repeats or counts none.
    private static bool Consistent(SearchExecutionGroup group, DeclarationTotals totals)
    {
        var repositories = new HashSet<ulong>();
        var languages = new HashSet<string>(StringComparer.Ordinal);
        ulong inRepositories = 0, inLanguages = 0;
        foreach (var entry in totals.Repositories)
        {
            if (entry.Declarations == 0 || !group.Builds.Any(x => (ulong)x.RepositoryId == entry.RepositoryId)
                || !repositories.Add(entry.RepositoryId)) return false;
            inRepositories = checked(inRepositories + entry.Declarations);
        }

        foreach (var entry in totals.Languages)
        {
            if (entry.Declarations == 0 || entry.Language.Length == 0 || !languages.Add(entry.Language)) return false;
            inLanguages = checked(inLanguages + entry.Declarations);
        }
        return inRepositories == totals.Declarations && inLanguages == totals.Declarations;
    }

    // Declaration hits merge by their engine order keys.
    private static int Compare(SymbolLookupHit left, SymbolLookupHit right) => SearchRankComparer.Instance.Compare(left.Order, right.Order);

    private static PreparedCodeRead Intersect(PreparedCodeRead prior, PreparedCodeRead current)
    {
        if (current.Authority.TenantId != prior.Authority.TenantId || current.Authority.ActorId != prior.Authority.ActorId
            || current.ContinuityId != prior.ContinuityId)
        {
            throw new OperationFailure(FailureCode.PermissionDenied, "Symbol confirmation belongs to another invocation.");
        }

        var ids = prior.Repositories.Select(x => x.RepositoryId).ToHashSet();
        var routes = current.Repositories.Where(x => ids.Contains(x.RepositoryId)).ToArray();
        if (routes.Length == 0) throw new OperationFailure(FailureCode.PermissionDenied, "Current repository access is required.");

        var kept = routes.Select(x => x.RepositoryId).ToHashSet();
        return current with
        {
            Repositories = routes,
            ExpiresAt = prior.ExpiresAt < current.ExpiresAt ? prior.ExpiresAt : current.ExpiresAt,
            ScopeReduced = prior.ScopeReduced || current.ScopeReduced || routes.Length != ids.Count,
            Selection = current.Selection is null ? null : current.Selection with
            {
                View = current.Selection.View with
                {
                    Included = current.Selection.View.Included.Where(x => kept.Contains(x.RepositoryId)).ToArray(),
                    Excluded = current.Selection.View.Excluded
                        .Where(x => prior.Selection?.View.Excluded.Any(p => p.RepositoryId == x.RepositoryId) == true).ToArray(),
                },
            },
        };
    }

    private sealed class LookupAttempt : IDisposable
    {
        private ReplicaSelector.Lease? _route;
        public SearchExecutionGroup Group { get; }
        public SymbolLookupPage? Page { get; set; }
        public SearchCallFailure Failure { get; }
        public PreparedCodeRead? Read { get; init; }
        // Why the engine does not run the lookup, which ends the whole operation; null for every other answer.
        public QueryError? InvalidQuery { get; init; }

        public LookupAttempt(SearchExecutionGroup group, SearchCallFailure failure)
        {
            Group = group;
            Failure = failure;
        }

        public LookupAttempt(SearchExecutionGroup group, SymbolLookupPage page, ReplicaSelector.Lease route)
        {
            Group = group;
            Page = page;
            _route = route;
        }

        public void Confirm(PreparedCodeRead read)
        {
            var route = Interlocked.Exchange(ref _route, null);
            route?.Succeeded(Group.EligibleReplicas(read).Contains(route.Node));
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _route, null)?.Dispose();
            Page = null;
        }
    }

    private static OperationFailure Invalid() => new(FailureCode.InvalidArgument, "Symbol lookup requires bounded name/kind and lookup options.");
    private static OperationFailure Inconsistent() => new(FailureCode.Unavailable, "The engine returned inconsistent symbol lookup data.");
}
