using Corfedo.Contracts.Ai;
using Corfedo.Data.Entities.Integrations;

namespace Corfedo.Channel.Integrations.Deliveries.Relay;

/// <summary>How a delivered run ended, as the delivery records it.</summary>
public static class RelayOutcome
{
    public static bool Completed(AiRunOutcome? outcome) =>
        outcome is AiRunOutcome.Completed or AiRunOutcome.CompletedBudgetLimited or AiRunOutcome.CompletedTruncated or AiRunOutcome.CompletedDeadlineLimited;

    public static IntegrationRunEnding Ending(AiRunOutcome? outcome) => outcome switch
    {
        _ when Completed(outcome) => IntegrationRunEnding.Completed,
        AiRunOutcome.Cancelled => IntegrationRunEnding.Stopped,
        AiRunOutcome.LimitReached or AiRunOutcome.CostCapReached or AiRunOutcome.ContextExhausted => IntegrationRunEnding.LimitReached,
        _ => IntegrationRunEnding.Failed
    };
}
