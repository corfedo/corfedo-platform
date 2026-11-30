using Corfedo.Contracts.Configuration;
using Corfedo.Contracts.Authorization;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Traces;

/// <summary>
/// The installation ceiling of agent traces: the highest levels the tenant's Every run row may enable, a subset of Structure, Content and
/// Costs. A tenant cannot raise it; lowering it applies on the next read.
/// </summary>
public sealed record AgentTraceOptions : ISettings
{
    public static string Section => "Ai:Traces";

    public const AgentTraceLevels Configurable = AgentTraceLevels.Structure | AgentTraceLevels.Content | AgentTraceLevels.Costs;

    public AgentTraceLevels AdministratorLevels { get; init; } = Configurable;

    public void Validate()
    {
        if ((AdministratorLevels & ~Configurable) != 0 || AdministratorLevels != AgentTraceScopes.Normalize(AdministratorLevels))
            throw new InvalidOperationException(
                "Ai:Traces:AdministratorLevels is None or Structure with any of Content and Costs.");
    }
}

/// <summary>
/// The levels a viewer has on each access path before the run itself is considered. Own runs: holders of ConversationsRead on runs they
/// started in conversations they own, at the tenant's Own runs row. Every run: holders of AgentTracesRead at the Every run row within the
/// installation ceiling, with System prompt for holders of AiManage whenever Structure applies.
/// </summary>
public readonly record struct AgentTraceScopes
{
    public required AgentTraceLevels OwnRuns { get; init; }
    public required AgentTraceLevels EveryRun { get; init; }

    public static AgentTraceScopes Of(TenantPermissions held, AgentTraceLevels ownRuns, AgentTraceLevels everyRun, AgentTraceOptions ceiling)
    {
        var own = (held & TenantPermissions.ConversationsRead) != 0 ? Normalize(ownRuns) : AgentTraceLevels.None;
        var every = (held & TenantPermissions.AgentTracesRead) != 0 ? Normalize(everyRun & ceiling.AdministratorLevels) : AgentTraceLevels.None;
        if (every != AgentTraceLevels.None && (held & TenantPermissions.AiManage) != 0) every |= AgentTraceLevels.SystemPrompt;
        return new() { OwnRuns = own, EveryRun = every };
    }

    /// <summary>Every level requires Structure; without it nothing is shown.</summary>
    public static AgentTraceLevels Normalize(AgentTraceLevels levels) =>
        (levels & AgentTraceLevels.Structure) != 0 ? levels & (AgentTraceLevels.Structure | AgentTraceLevels.Content | AgentTraceLevels.SystemPrompt | AgentTraceLevels.Costs)
            : AgentTraceLevels.None;
}
