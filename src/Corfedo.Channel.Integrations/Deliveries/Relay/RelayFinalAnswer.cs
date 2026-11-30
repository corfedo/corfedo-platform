using Corfedo.Channel.Integrations.Sessions;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Microsoft.Extensions.Logging;

namespace Corfedo.Channel.Integrations.Deliveries.Relay;

/// <summary>
/// The final read of a delivery's run: its stored answer, steps, tool calls and evidence from the run's conversation, as the requester reads
/// it through the installation and as Web shows it. The conversation is read a message at a time from the newest until the run is found.
/// </summary>
public static class RelayFinalAnswer
{
    /// <summary>
    /// The run as its conversation shows it. An installation that is no longer eligible fails with <see cref="RelayInstallationInactive"/>, a
    /// deleted conversation with <see cref="RelayConversationDeleted"/>, and a conversation that no longer shows the run, or cannot be read for
    /// another reason that a repeat does not fix, with <see cref="RelayRunUnreadable"/>.
    /// </summary>
    public static async Task<AiConversationRun> ReadAsync(IIntegrationAgentRuns runs, IntegrationActor actor, Guid conversationId, Guid runId, ILogger logger,
        CancellationToken cancellationToken)
    {
        int? before = null;
        while (true)
        {
            GetConversationResponse page;
            try
            {
                page = await runs.GetConversationAsync(actor, new() { ConversationId = conversationId, BeforeOrdinal = before, Limit = 1 }, cancellationToken);
            }
            catch (OperationFailure failure) when (failure.Code == FailureCode.Unauthenticated)
            {
                throw new RelayInstallationInactive();
            }
            catch (OperationFailure failure) when (failure.Code == FailureCode.ConversationDeleted)
            {
                throw new RelayConversationDeleted();
            }
            catch (OperationFailure failure) when (failure.Code is not (FailureCode.Unavailable or FailureCode.DeadlineExceeded or FailureCode.ResourceExhausted))
            {
                logger.LogInformation("The conversation of run {RunId} can no longer be read for its delivery ({Code}).", runId, failure.Code);
                throw new RelayRunUnreadable();
            }
            if (page.Messages.SelectMany(x => x.Runs).FirstOrDefault(x => x.RunId == runId) is { } run) return run;
            if (page.EarlierBeforeOrdinal is not { } earlier) throw new RelayRunUnreadable();
            before = earlier;
        }
    }
}
