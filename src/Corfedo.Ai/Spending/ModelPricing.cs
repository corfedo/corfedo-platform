using Corfedo.Ai.Prompts;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Spending;

/// <summary>
/// The prices that spending rules depend on. While spending limits are enabled, every model that the current version of a profile or an
/// unfinished run selects has a price on its connection; otherwise the models of those with a cost cap do. A subagent model is selected only
/// where subagents can run: a profile version whose tools include delegate, or a run that offers it. Configuration writers check the rule
/// after their change while holding the AI configuration lock, so it holds under concurrency.
/// </summary>
internal static class ModelPricing
{
    private const string Violation = "Spending limits and cost caps require a price for every model that a profile or an unfinished run selects.";

    /// <summary>A selection's distinct models: its model and, where it delegates, the model of its subagents.</summary>
    public static string[] Models(string model, string? subagentModel, bool delegates) =>
        !delegates || subagentModel is null || subagentModel == model ? [model] : [model, subagentModel];

    /// <summary>Checks the rule against the tenant's configuration as the current transaction sees it.</summary>
    public static async Task RequireAsync(CorfedoDbContext db, CancellationToken cancellationToken)
    {
        var limits = await SpendingLimits.EnabledAsync(db, cancellationToken);
        var versions = await (from profile in db.AgentProfiles.AsNoTracking()
                              join version in db.AgentProfileVersions.AsNoTracking()
                                  on new { profile.TenantId, profile.ProfileId, Version = profile.CurrentVersion }
                                  equals new { version.TenantId, version.ProfileId, version.Version }
                              where !profile.IsDeleted && (limits || version.Settings.CostCap != null)
                              select new { Connection = version.ProviderConnectionId, version.Model, version.SubagentModel, version.Settings.Tools })
            .ToArrayAsync(cancellationToken);
        // A run stores its subagent model only when it offers delegate.
        var runs = await db.AgentRuns.AsNoTracking().Where(x => x.Outcome == null && (limits || x.CostCap != null))
            .Select(x => new { Connection = x.ProviderConnectionId, x.Model, x.SubagentModel }).ToArrayAsync(cancellationToken);
        var required = versions.SelectMany(x => Models(x.Model, x.SubagentModel, x.Tools.Contains(CoreTools.Delegate)).Select(model => (x.Connection, model)))
            .Concat(runs.SelectMany(x => Models(x.Model, x.SubagentModel, true).Select(model => (x.Connection, model)))).ToHashSet();
        if (required.Count != 0 && !required.IsSubsetOf(await PricedAsync(db, [.. required.Select(x => x.Connection).Distinct()], cancellationToken)))
            throw new OperationFailure(FailureCode.Conflict, Violation);
    }

    /// <summary>Requires prices for the given models of one connection.</summary>
    public static async Task RequirePricedAsync(CorfedoDbContext db, Guid connection, string[] models, CancellationToken cancellationToken)
    {
        var priced = await PricedAsync(db, [connection], cancellationToken);
        if (models.Any(model => !priced.Contains((connection, model)))) throw new OperationFailure(FailureCode.Conflict, Violation);
    }

    private static async Task<HashSet<(Guid Connection, string Model)>> PricedAsync(CorfedoDbContext db, Guid[] connections, CancellationToken cancellationToken) =>
        (await db.AiModelPrices.AsNoTracking().Where(x => connections.Contains(x.ProviderConnectionId)).Select(x => new { x.ProviderConnectionId, x.Model })
            .Distinct().ToArrayAsync(cancellationToken)).Select(x => (x.ProviderConnectionId, x.Model)).ToHashSet();
}
