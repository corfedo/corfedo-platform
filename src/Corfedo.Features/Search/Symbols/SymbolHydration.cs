using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Grpc.Core;
using Corfedo.Features.Engine;
using Corfedo.Features.Search.Engine;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Reads;

namespace Corfedo.Features.Search.Symbols;

public sealed record HydratedSymbols
{
    public required PreparedCodeRead Read { get; init; }
    public required IReadOnlyList<CodeSymbolMatch> Matches { get; init; }
    public required ExecutionSummary Execution { get; init; }
}

public sealed class SymbolHydration(CodeReads reads, EngineConnections connections, ReplicaSelector selector)
{
    public async Task<HydratedSymbols> ExecuteAsync(IReadOnlyList<SearchExecutionGroup> groups, IReadOnlyList<HydrateTarget> winners,
        PreparedCodeRead read, uint snippetBytes, ReadBudget budget, ReadAdmission.RequestLease admission)
    {
        var results = new Dictionary<HydrateTarget, CodeSymbolMatch>();
        var names = read.Names();
        var summary = new ExecutionSummary();
        var remainingBytes = CodeReadLimits.MaximumHitBytes;
        var selected = groups.Where(g => winners.Any(h => g.Contains(h.File))).ToArray();
        for (var index = 0; index < selected.Length; index++)
        {
            var group = selected[index];
            read = await reads.ConfirmAsync(new() { Snapshot = read, AllowScopeReduction = true }, budget.Token);
            var allowed = read.Repositories.Select(x => (ulong)x.RepositoryId).ToHashSet();
            var references = winners.Where(x => group.Contains(x.File) && allowed.Contains(x.File.RepositoryId))
                .Select(x => x.Clone()).ToArray();
            if (references.Length == 0) continue;
            HydrateResponse? response = null;
            string? exclude = null;
            var share = budget.RemainingWorkUnits / (ulong)(selected.Length - index);
            for (var attempt = 0; attempt < 2 && share != 0; attempt++)
            {
                budget.Check();
                // The recheck precedes every content fetch, including failover; each replica covers the whole original group.
                read = await reads.ConfirmAsync(new() { Snapshot = read, AllowScopeReduction = true }, budget.Token);
                allowed = read.Repositories.Select(x => (ulong)x.RepositoryId).ToHashSet();
                references = references.Where(x => allowed.Contains(x.File.RepositoryId)).ToArray();
                if (references.Length == 0) break;
                using var chosen = selector.Acquire(group.EligibleReplicas(read), exclude);
                if (chosen is null) break;
                using var work = budget.AllocateRemaining(share);
                if (work is null) break;
                var dispatched = false;
                try
                {
                    using var permit = await admission.EnterNodeAsync(chosen.Node.NodeId);
                    using var connection = connections.Get(chosen.Node);
                    read = await reads.ConfirmAsync(new() { Snapshot = read, AllowScopeReduction = true }, budget.Token);
                    if (!group.EligibleReplicas(read).Contains(chosen.Node))
                    {
                        work.Account(0);
                        break;
                    }
                    budget.Check();
                    var input = new HydrateRequest
                    {
                        Scope = new() { TenantId = EngineGuid.ToBytes(group.TenantId), RepositoryIds = { references.Select(x => x.File.RepositoryId).Distinct() } },
                        Builds = group.Pins(references.Select(x => x.File.RepositoryId).Distinct()),
                        Targets = { references }, SnippetBytes = snippetBytes,
                        Budget = new() { DeadlineMs = (uint)Math.Max(1, Math.Ceiling(budget.Remaining.TotalMilliseconds)), MaxWorkUnits = work.Units }
                    };
                    using var call = connection.Channel.Query.HydrateAsync(input,
                        deadline: DateTime.UtcNow + budget.Remaining, cancellationToken: budget.Token);
                    dispatched = true;
                    var received = await call.ResponseAsync;
                    Validate(input, received);
                    if (received.Execution.PartialReasons.Count == 0) work.Account(received.Execution.WorkUnits);
                    read = await reads.ConfirmAsync(new() { Snapshot = read, AllowScopeReduction = true }, budget.Token);
                    var qualified = group.EligibleReplicas(read).Contains(chosen.Node);
                    chosen.Succeeded(qualified);
                    if (qualified) response = received;
                    break;
                }
                catch (RpcException) when (budget.Token.IsCancellationRequested)
                {
                    budget.Check();
                    throw;
                }
                catch (RpcException error)
                {
                    chosen.Failed(error);
                    if (!dispatched) work.Account(0);
                    if (!ReplicaSelector.IsTransportFailure(error)) throw new OperationFailure(error.StatusCode switch
                    {
                        StatusCode.ResourceExhausted => FailureCode.ResourceExhausted, StatusCode.DeadlineExceeded => FailureCode.DeadlineExceeded,
                        StatusCode.InvalidArgument => FailureCode.InvalidArgument, _ => FailureCode.Unavailable
                    }, "Symbol hydration could not complete.");
                    exclude = chosen.Node.NodeId;
                    share = Math.Min(share, budget.RemainingWorkUnits);
                }
            }
            if (response is not null)
            {
                remainingBytes -= response.CalculateSize();
                if (remainingBytes < 0) throw new OperationFailure(FailureCode.ResourceExhausted, "Hydrated symbols exceed the output allowance.");
                summary.WorkUnits = checked(summary.WorkUnits + response.Execution.WorkUnits);
                summary.ArtifactsExamined = checked(summary.ArtifactsExamined + response.Execution.ArtifactsExamined);
                summary.RetainedResults = checked(summary.RetainedResults + response.Execution.RetainedResults);
                foreach (var reason in response.Execution.PartialReasons)
                    if (!summary.PartialReasons.Contains(reason)) summary.PartialReasons.Add(reason);
                foreach (var match in response.Matches) results.Add(match.Target, Map(match, group, names));
            }
            else
            {
                var reason = budget.RemainingWorkUnits == 0 ? PartialReason.WorkLimit : PartialReason.UnavailableArtifact;
                if (!summary.PartialReasons.Contains(reason)) summary.PartialReasons.Add(reason);
                foreach (var reference in references) results.Add(reference, Map(new() { Target = reference, Status = ReadStatus.Unavailable }, group, names));
            }
        }
        return new() { Read = read, Execution = summary,
            Matches = winners.Where(x => results.ContainsKey(x)).Select(x => results[x]).ToArray() };
    }

    private static void Validate(HydrateRequest input, HydrateResponse response)
    {
        if (response.Execution is not { } execution || execution.WorkUnits > input.Budget.MaxWorkUnits
            || execution.PartialReasons.Count > 6 || execution.PartialReasons.Any(x => x == PartialReason.Unspecified || !Enum.IsDefined(x))
            || response.Matches.Count != input.Targets.Count || response.CalculateSize() > CodeReadLimits.MaximumHitBytes) throw Invalid();
        for (var i = 0; i < response.Matches.Count; i++)
        {
            var match = response.Matches[i];
            if (!input.Targets[i].Equals(match.Target) || !Enum.IsDefined(match.Status) || match.Status == ReadStatus.Unspecified) throw Invalid();
            if (match.Status != ReadStatus.Found)
            {
                if (match.Symbol is not null || match.Path.Length != 0 || match.Snippet.Length != 0) throw Invalid();
                continue;
            }
            if (match.Symbol is not { } symbol || symbol.Ordinal != match.Target.SymbolOrdinal
                || symbol.Name.Length == 0 || symbol.Kind == SymbolKind.Unspecified || !Enum.IsDefined(symbol.Kind)
                || symbol.Range is not { } range || !range.Equals(match.Target.Range) || range.End < range.Start
                || range.End > CodeReadLimits.MaximumFileBytes || symbol.StartLine < 1 || symbol.StartLine > symbol.EndLine
                || symbol.HasParentOrdinal && symbol.ParentOrdinal == symbol.Ordinal
                || match.Path.Length is < 1 or > 4096 || Encoding.UTF8.GetByteCount(match.Snippet) > input.SnippetBytes) throw Invalid();
        }
    }
    private static CodeSymbolMatch Map(HydratedMatch value, SearchExecutionGroup group, IReadOnlyDictionary<long, string> names) => new()
    {
        Source = new() { Repository = names[checked((long)value.Target.File.RepositoryId)], RepositoryId = checked((long)value.Target.File.RepositoryId),
            Revision = group.Revision(value.Target.File.RepositoryId) },
        Status = CodeReadStatuses.Map(value.Status),
        Path = value.Status == ReadStatus.Found ? value.Path : null, Snippet = value.Status == ReadStatus.Found ? value.Snippet : null,
        Language = value.Status == ReadStatus.Found ? value.Language : null,
        Symbol = value.Symbol is not { } symbol ? null : ListCodeSymbolsHandler.Symbol(symbol)
    };
    private static OperationFailure Invalid() => new(FailureCode.Unavailable, "The engine returned inconsistent symbol hydration.");
}
