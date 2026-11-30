using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Engine;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Reads;
using Google.Protobuf;
using Grpc.Core;

namespace Corfedo.Features.Search.Execution;

/// <summary>
/// One execution group's tally: the counts its steps added up, where its next step starts, and the replica lease of its last validated
/// step, which reports the replica's success once the operation confirms access.
/// </summary>
public sealed class TallyGroupProgress : IDisposable
{
    private readonly HashSet<ulong> _members;
    private ReplicaSelector.Lease? _route;
    internal TallyGroupProgress(SearchExecutionGroup group)
    {
        Group = group;
        _members = group.Builds.Select(x => (ulong)x.RepositoryId).ToHashSet();
    }
    public SearchExecutionGroup Group { get; }
    // The tally key the next step counts after; empty before the first step.
    internal ByteString After { get; private set; } = ByteString.Empty;
    // The repository the last step stopped in: the group's repositories with a lower ID are counted completely, this one partly, and
    // none with a higher ID. 0 before the first step and once the group is complete.
    public ulong Reached { get; private set; }
    // A step reached the end of the group's scope.
    public bool Complete { get; private set; }
    // Why the group stopped before the end of its scope; None while it runs and once it is complete.
    public SearchCallFailure Failure { get; internal set; }
    // A step reported an unavailable artifact or a file over the size limit, which the counts leave out.
    public bool Gap { get; private set; }
    // Why the engine does not run the query, which ends the whole tally; null for every other answer.
    internal QueryError? InvalidQuery { get; set; }
    public IReadOnlyDictionary<ulong, ulong> Repositories => _repositories;
    public IReadOnlyDictionary<string, ulong> Languages => _languages;
    // The query's texts the engine did not search, the same in every step; null before the first validated step.
    public IReadOnlyList<string>? UnsearchedTexts { get; private set; }
    internal bool Running => !Complete && Failure == SearchCallFailure.None;
    private readonly Dictionary<ulong, ulong> _repositories = [];
    private readonly Dictionary<string, ulong> _languages = new(StringComparer.Ordinal);

    // The step's counts are validated before any is added: every file is in one repository of the group and has one language label; a
    // step stopped by the deadline, the work limit, cancellation or the response size has a next; and a nonempty next lies after the
    // step's start, comes with the reason the step stopped and names the group's repository it lies in, not below the previous step's;
    // and the step names the texts not searched that the previous steps named. Returns false for an inconsistent step, which adds
    // nothing. A validated step's lease replaces the one held before.
    internal bool Add(TallyStep step, ReplicaSelector.Lease route)
    {
        var reasons = step.Execution.PartialReasons;
        if (reasons.Any(x => x == PartialReason.Unspecified || !Enum.IsDefined(x))) return false;
        var stopped = reasons.Any(x => x is PartialReason.Deadline or PartialReason.WorkLimit or PartialReason.Cancelled or PartialReason.OutputTruncated);
        if (step.Next.IsEmpty ? stopped || step.NextRepositoryId != 0
            : !stopped || !SearchRankComparer.Valid(step.Next) || step.Next.Span.SequenceCompareTo(After.Span) <= 0
              || !_members.Contains(step.NextRepositoryId) || step.NextRepositoryId < Reached)
            return false;
        if (UnsearchedTexts is not null && !UnsearchedTexts.SequenceEqual(step.UnsearchedTexts, StringComparer.Ordinal)) return false;
        var repositories = new HashSet<ulong>();
        var languages = new HashSet<string>(StringComparer.Ordinal);
        ulong inRepositories = 0, inLanguages = 0;
        foreach (var entry in step.Repositories)
        {
            if (entry.Files == 0 || !_members.Contains(entry.RepositoryId) || !repositories.Add(entry.RepositoryId)) return false;
            inRepositories = checked(inRepositories + entry.Files);
        }
        foreach (var entry in step.Languages)
        {
            if (entry.Files == 0 || entry.Language.Length == 0 || !languages.Add(entry.Language)) return false;
            inLanguages = checked(inLanguages + entry.Files);
        }
        if (inRepositories != step.Files || inLanguages != step.Files) return false;
        foreach (var entry in step.Repositories) _repositories[entry.RepositoryId] = checked(_repositories.GetValueOrDefault(entry.RepositoryId) + entry.Files);
        foreach (var entry in step.Languages) _languages[entry.Language] = checked(_languages.GetValueOrDefault(entry.Language) + entry.Files);
        Gap |= reasons.Any(x => x is PartialReason.UnavailableArtifact or PartialReason.FilePolicySkip);
        Reached = step.NextRepositoryId;
        UnsearchedTexts ??= [.. step.UnsearchedTexts];
        if (step.Next.IsEmpty) Complete = true;
        else After = step.Next;
        Interlocked.Exchange(ref _route, route)?.Dispose();
        return true;
    }

    // A held probe keeps its node closed to every other call, the group's next step included, so it is released before that step, which
    // probes the node again.
    internal void ReleaseProbe()
    {
        if (_route is { Probe: true }) Interlocked.Exchange(ref _route, null)?.Dispose();
    }

    // Reports the last validated step's replica as succeeded when the confirmed read still qualifies it for the group's pins.
    public void Confirm(PreparedCodeRead confirmed)
    {
        var route = Interlocked.Exchange(ref _route, null);
        route?.Succeeded(Group.EligibleReplicas(confirmed).Contains(route.Node));
    }

    public void Dispose() => Interlocked.Exchange(ref _route, null)?.Dispose();
}

/// <summary>
/// Runs the engine's Tally over a read's execution groups. Every round sends the next step of each group still running, in waves of
/// at most ConcurrentGroups calls, each step funded with an equal share of the remaining work that is reserved for every group of the
/// wave before any is dispatched, and sends the step's next back in the following round, so every group takes its first step before
/// any takes a second. A group ends at the end of its scope, a step without progress, an inconsistent step, a failure, when no work
/// remains, or at the operation's deadline; the steps up to then keep their counts, and the other groups go on. A query the engine does
/// not run ends the whole tally with the parser's kind of failure. A missing build or a
/// transport failure moves the step to another replica of the group's pins once. The caller confirms or disposes the returned groups,
/// which hold the replica leases of their last validated steps.
/// </summary>
public sealed class SearchTally(EngineSearchCall engine, ReplicaSelector selector, ReadExecutionOptions limits)
{
    public async Task<IReadOnlyList<TallyGroupProgress>> ExecuteAsync(IReadOnlyList<SearchExecutionGroup> groups, PreparedCodeRead snapshot,
        SearchAst query, uint maxFileBytes, ReadBudget budget, ReadAdmission.RequestLease admission)
    {
        limits.Validate();
        var progress = groups.Select(x => new TallyGroupProgress(x)).ToArray();
        try
        {
            for (var pending = progress; pending.Length != 0; pending = pending.Where(x => x.Running).ToArray())
                for (var offset = 0; offset < pending.Length; offset += limits.ConcurrentGroups)
                {
                    var wave = pending.Skip(offset).Take(limits.ConcurrentGroups).ToArray();
                    var share = budget.RemainingWorkUnits / (ulong)(pending.Length - offset);
                    if (share == 0)
                    {
                        foreach (var group in wave) group.Failure = SearchCallFailure.ResourceLimit;
                        continue;
                    }
                    // Every primary of the wave is reserved before any is dispatched, so a failover cannot take a sibling's share.
                    var allocations = new List<ReadBudget.WorkAllocation>(wave.Length);
                    try
                    {
                        foreach (var _ in wave) allocations.Add(budget.Allocate(share));
                    }
                    catch (OperationFailure error) when (error.Code == FailureCode.DeadlineExceeded)
                    {
                        foreach (var allocation in allocations) allocation.Account(0);
                        foreach (var group in wave) group.Failure = SearchCallFailure.Deadline;
                        continue;
                    }
                    catch
                    {
                        foreach (var allocation in allocations) allocation.Account(0);
                        throw;
                    }
                    await Task.WhenAll(wave.Select((group, index) =>
                        StepAsync(group, snapshot, query, maxFileBytes, share, allocations[index], budget, admission)));
                    // A query the engine does not run fails the tally like a parse error, with no counts.
                    if (wave.FirstOrDefault(x => x.InvalidQuery is not null)?.InvalidQuery is { } reason) throw CodeQueryParser.NotRun(reason);
                }
            return progress;
        }
        catch
        {
            foreach (var group in progress) group.Dispose();
            throw;
        }
    }

    private async Task StepAsync(TallyGroupProgress group, PreparedCodeRead snapshot, SearchAst query, uint maxFileBytes, ulong share,
        ReadBudget.WorkAllocation primary, ReadBudget budget, ReadAdmission.RequestLease admission)
    {
        var failed = await AttemptAsync(group, snapshot, query, maxFileBytes, share, primary, budget, admission, null);
        if (failed is not null) failed = await AttemptAsync(group, snapshot, query, maxFileBytes, share, null, budget, admission, failed);
        if (failed is not null) group.Failure = SearchCallFailure.Unavailable;
    }

    // One engine call of the group's next step, funded by the reserved allocation or, for a failover, by up to a share of the remaining
    // work. Returns the node to fail over from after a missing build or a transport failure; otherwise null, with the step's counts
    // added or the group's failure set.
    private async Task<string?> AttemptAsync(TallyGroupProgress group, PreparedCodeRead snapshot, SearchAst query, uint maxFileBytes,
        ulong share, ReadBudget.WorkAllocation? allocation, ReadBudget budget, ReadAdmission.RequestLease admission, string? exclude)
    {
        if (EngineStepDeadline.Milliseconds(budget.Remaining) is null)
        {
            allocation?.Account(0);
            Expired(budget);
            group.Failure = SearchCallFailure.Deadline;
            return null;
        }
        ReplicaSelector.Lease? route = null;
        var dispatched = false;
        try
        {
            allocation ??= budget.AllocateRemaining(share);
            if (allocation is null)
            {
                group.Failure = SearchCallFailure.ResourceLimit;
                return null;
            }
            group.ReleaseProbe();
            route = selector.Acquire(group.Group.EligibleReplicas(snapshot), exclude);
            if (route is null)
            {
                allocation.Account(0);
                group.Failure = SearchCallFailure.Unavailable;
                return null;
            }
            using var permit = await admission.EnterNodeAsync(route.Node.NodeId);
            if (EngineStepDeadline.Milliseconds(budget.Remaining) is not { } deadline)
            {
                allocation.Account(0);
                group.Failure = SearchCallFailure.Deadline;
                return null;
            }
            var request = new TallyRequest
            {
                Scope = group.Group.Scope(), Query = query, MaxFileBytes = maxFileBytes, Builds = group.Group.Pins(), After = group.After,
                Budget = new() { DeadlineMs = deadline, MaxWorkUnits = allocation.Units }
            };
            if (request.CalculateSize() > CodeReadLimits.MaximumEngineMessageBytes)
                throw new OperationFailure(FailureCode.ResourceExhausted, "The complete tally group exceeds the engine message limit.");
            var response = await engine.ExecuteAsync(route.Node, request, DateTime.UtcNow + budget.Remaining, () => dispatched = true, budget.Token);
            switch (response.ResultCase)
            {
                case TallyResponse.ResultOneofCase.MissingBuilds:
                    // The engine checks what the request pins before starting metered execution.
                    allocation.Account(0);
                    return route.Node.NodeId;
                case TallyResponse.ResultOneofCase.InvalidQuery:
                    // Every node gives the same answer for the query and does no work for it.
                    allocation.Account(0);
                    group.InvalidQuery = response.InvalidQuery.Reason;
                    return null;
                case TallyResponse.ResultOneofCase.NoProgress when SearchGroupCall.NotSearched(response.NoProgress, allocation) is { } failure:
                    // A step that stopped before it passed its start keeps its full debit and ends the group.
                    allocation.Dispose();
                    group.Failure = failure;
                    return null;
                case TallyResponse.ResultOneofCase.Step when response.Step.Execution is { } execution && execution.WorkUnits <= allocation.Units:
                    // An inconsistent step keeps its full debit and ends the group like any other rejected answer.
                    if (!group.Add(response.Step, route))
                    {
                        allocation.Dispose();
                        group.Failure = SearchCallFailure.Rejected;
                        return null;
                    }
                    route = null;
                    // Steps add up, so a validated step costs the work it reports, also when it stopped; the rest funds later steps.
                    allocation.Account(execution.WorkUnits);
                    return null;
                default:
                    allocation.Dispose(); group.Failure = SearchCallFailure.Rejected;
                    return null;
            }
        }
        catch (RpcException error) when (!budget.Token.IsCancellationRequested)
        {
            route?.Failed(error);
            Finish(allocation, dispatched);
            if (ReplicaSelector.IsTransportFailure(error)) return route?.Node.NodeId;
            group.Failure = SearchGroupCall.Failure(error.StatusCode);
            return null;
        }
        catch (OperationFailure error) when (error.Code == FailureCode.ResourceExhausted && !dispatched)
        {
            // The node's admission queue is full, or the group's request exceeds the engine message limit.
            Finish(allocation, dispatched);
            group.Failure = SearchCallFailure.ResourceLimit;
            return null;
        }
        catch (OperationFailure error) when (error.Code is FailureCode.Unavailable or FailureCode.Unauthenticated)
        {
            // The node's connection is not current or has no workload credentials; the group ends and the others go on.
            Finish(allocation, dispatched);
            group.Failure = SearchCallFailure.Unavailable;
            return null;
        }
        catch (Exception error) when (error is OperationCanceledException or RpcException or OperationFailure { Code: FailureCode.DeadlineExceeded })
        {
            Finish(allocation, dispatched);
            Expired(budget);
            group.Failure = SearchCallFailure.Deadline;
            return null;
        }
        catch
        {
            Finish(allocation, dispatched);
            throw;
        }
        finally
        {
            route?.Dispose();
        }
    }

    // An allocation that never reached the engine performed no work; a dispatched one keeps its debit.
    private static void Finish(ReadBudget.WorkAllocation? allocation, bool dispatched)
    {
        if (dispatched) allocation?.Dispose();
        else allocation?.Account(0);
    }

    // The operation's deadline ends a group's steps; the caller's cancellation ends the tally.
    private static void Expired(ReadBudget budget)
    {
        try
        {
            budget.Check();
        }
        catch (OperationFailure error) when (error.Code == FailureCode.DeadlineExceeded) { }
    }
}
