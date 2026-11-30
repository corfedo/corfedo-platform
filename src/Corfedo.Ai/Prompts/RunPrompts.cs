using System.Security.Cryptography;
using System.Text.Json;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Prompts;

/// <summary>Storage of the system prompts of a run's compositions.</summary>
internal static class RunPrompts
{
    /// <summary>
    /// Stores the system prompt of one of the run's compositions with its included and omitted sections, under the SHA-256 of the three;
    /// prompts are shared by every run of the tenant with the same composition inputs, and concurrent starts may insert the same one.
    /// </summary>
    public static async Task StoreAsync(CorfedoDbContext db, Guid tenant, Guid run, AgentComposition composition, ComposedPrompt prompt, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // The JSON columns hold the property names of the entities' complex types.
        var sections = JsonSerializer.Serialize(prompt.Sections);
        var omissions = JsonSerializer.Serialize(prompt.Omissions);
        var hash = Hash(prompt);
        await RunDefinitions.StoreAsync(db, $"""
            INSERT INTO ai.prompt_definitions ("TenantId", "Hash", "Text", "Sections", "Omissions", "CreatedAt")
            VALUES ({tenant}, {hash}, {prompt.SystemPrompt}, {sections}::jsonb, {omissions}::jsonb, {now})
            ON CONFLICT DO NOTHING
            """, $"""SELECT 1 AS "Value" FROM ai.prompt_definitions WHERE "TenantId" = {tenant} AND "Hash" = {hash} FOR KEY SHARE""", cancellationToken);
        db.AgentRunPrompts.Add(new() { TenantId = tenant, RunId = run, Composition = composition, PromptHash = hash });
    }

    /// <summary>The SHA-256 of the prompt's text, sections and omissions in one canonical JSON document.</summary>
    public static byte[] Hash(ComposedPrompt prompt) =>
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Text = prompt.SystemPrompt, prompt.Sections, prompt.Omissions }));
}
