using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Providers;

/// <summary>The limits a model runs with: those an administrator entered for it on its provider connection, else <see cref="ModelLimits.Defaults"/>.</summary>
public sealed record AgentModelFacts
{
    public required int ContextWindow { get; init; }
    public required int MaximumOutputTokens { get; init; }
    // The provider constrains answers to a JSON Schema for this model (Anthropic output format, OpenAI JSON Schema response format).
    public bool StructuredOutput { get; init; }
}

internal static class ModelLimits
{
    // Conservative limits of a model without entered limits; it runs without constrained JSON.
    public static readonly AgentModelFacts Defaults = new() { ContextWindow = 128_000, MaximumOutputTokens = 8_192 };

    public static async Task<AgentModelFacts> FindAsync(CorfedoDbContext db, Guid providerConnectionId, string model, CancellationToken cancellationToken) =>
        await db.AiModelLimits.AsNoTracking().Where(x => x.ProviderConnectionId == providerConnectionId && x.Model == model)
            .Select(x => new AgentModelFacts { ContextWindow = x.ContextWindow, MaximumOutputTokens = x.MaximumOutputTokens, StructuredOutput = x.StructuredOutput })
            .SingleOrDefaultAsync(cancellationToken) ?? Defaults;
}
