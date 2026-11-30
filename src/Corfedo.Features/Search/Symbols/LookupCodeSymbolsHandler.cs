using System.Diagnostics;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Features.Search.History;

namespace Corfedo.Features.Search.Symbols;

public sealed class LookupCodeSymbolsHandler(SymbolLookup lookup, GatewayReadEvents events) : IOperationHandler<LookupCodeSymbolsRequest, LookupCodeSymbolsResponse>
{
    public async ValueTask<LookupCodeSymbolsResponse> Handle(LookupCodeSymbolsRequest request, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var outcome = GatewayReadCompletedOutcome.Failed;
        LookupCodeSymbolsResponse? result = null;
        try
        {
            result = await lookup.ExecuteAsync(request, ct);
            outcome = result.Status switch { CodeSearchStatus.Complete => GatewayReadCompletedOutcome.Success,
                CodeSearchStatus.Partial => GatewayReadCompletedOutcome.Partial, _ => GatewayReadCompletedOutcome.Unavailable };
            return result;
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
            events.Publish(GatewayReadCompletedKind.SymbolLookup, null, true, false,
                SearchHistoryRecording.Disabled, outcome, result?.Matches.Count ?? 0, Stopwatch.GetElapsedTime(started),
                resultCountLowerBound: result?.Status != CodeSearchStatus.Complete);
        }
    }
}
