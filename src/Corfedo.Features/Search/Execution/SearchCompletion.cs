using Corfedo.Contracts.Execution;
using Corfedo.Features.Search.Reads;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Security;

namespace Corfedo.Features.Search.Execution;

public sealed record CompletedSearch
{
    public required PreparedCodeRead Read { get; init; }
    public required MergedSearch Page { get; init; }
    public string? Continuation { get; init; }
    public int RepositoriesSearched { get; init; }
}

/// <summary>Confirms current delivery authority before signing the position the page continues from.</summary>
public sealed class SearchCompletion(CodeReads reads, GatewayContinuationTokens tokens, ChangeFeedClock clock)
{
    // The plan's strategy supplies the continuation kind and intent; the position is the engine order key the page continues after.
    public async Task<CompletedSearch> CompleteAsync(SearchExecution execution, SearchExecutionPlan plan,
        PreparedCodeRead original, ReadBudget budget, ReadContinuation? previous = null)
    {
        var confirmed = await reads.ConfirmAsync(new ConfirmCodeRead { Snapshot = execution.ConfirmationInput, AllowScopeReduction = true }, budget.Token);
        budget.Check();
        if (previous?.ExpiresAt <= clock.DatabaseNow)
            throw new OperationFailure(FailureCode.ContinuationExpired, "The search continuation has expired. Start a new request.");
        var page = execution.Finish(confirmed);
        string? continuation = null;
        if (page.Next is { } next)
        {
            var strategy = plan.Strategy;
            continuation = tokens.Create(new()
            {
                Kind = strategy.ContinuationKind,
                IssuedAt = previous?.IssuedAt ?? original.AdmittedAt,
                ExpiresAt = previous?.ExpiresAt ?? original.AdmittedAt.AddSeconds(GatewayContinuationTokens.LifetimeSeconds),
                IntentHash = strategy.Intent,
                Position = next.ToByteArray()
            });
        }
        return new() { Read = confirmed, Page = page, Continuation = continuation, RepositoriesSearched = execution.RepositoriesSearched() };
    }
}
