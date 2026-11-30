using System.Security.Cryptography;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Ai;
using Corfedo.Ai.Prompts;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;

namespace Corfedo.Ai.Tests;

/// <summary>A provider connection and a profile in the fixture's tenant, stored directly.</summary>
internal static class AiTestData
{
    public static readonly IReadOnlyList<PlatformRole> Roles = [PlatformRole.Gateway, PlatformRole.AiApi];

    public sealed record Seeded
    {
        public required Guid Connection { get; init; }
        public required Guid Profile { get; init; }
    }

    public static async Task<Seeded> SeedAsync(IdentityFixture fixture, AgentProfileAvailability availability = AgentProfileAvailability.AllMembers,
        decimal? price = null, decimal? costCap = null, string? instructions = null, string name = "Default", Guid? connection = null,
        string model = "claude-haiku-5-5", IReadOnlyList<string>? tools = null, string? subagentModel = null)
    {
        await using var db = fixture.TenantDb();
        using var encryption = new SecretEncryption("ai-test", new Dictionary<string, byte[]> { ["ai-test"] = RandomNumberGenerator.GetBytes(32) });
        var now = DateTimeOffset.UtcNow;
        // A connection created through the host keeps its key readable by the host's encryption.
        var connectionId = connection ?? Guid.NewGuid();
        if (connection is null)
            db.Add(new AiProviderConnection
            {
                ProviderConnectionId = connectionId, TenantId = fixture.Tenant, Name = name, Settings = new AnthropicProviderSettings(),
                CredentialRef = new SecretStorage(db, encryption).AddTenant(fixture.Tenant,
                    AiProviderCredential.SecretPurpose(AiProviderCredentialKind.ApiKey), AiProviderCredential.Serialize(new AiProviderApiKey { Key = "key" })), CreatedAt = now
            });
        var profile = new AgentProfile
        {
            ProfileId = Guid.NewGuid(), TenantId = fixture.Tenant, Name = name, Availability = availability, CreatedAt = now
        };
        db.AddRange(profile, new AgentProfileVersion
        {
            TenantId = fixture.Tenant, ProfileId = profile.ProfileId, Version = 1, ProviderConnectionId = connectionId,
            Model = model, SubagentModel = subagentModel, Instructions = instructions, CreatedByActorId = fixture.Actor, CreatedAt = now,
            Settings = new()
            {
                Tools = [.. tools ?? CoreTools.ProfileTools], ModelCallBudget = 40, ToolCallsPerResponse = 16, ScriptCallsPerRun = 5000, OutputTokensPerCall = 8192,
                RunDeadlineSeconds = 900,
                MaximumDepth = 2, MaximumFanOut = 4, ContextThresholdPercent = 50, CostCap = costCap
            }
        });
        if (price is { } rate)
            db.Add(new AiModelPrice
            {
                TenantId = fixture.Tenant, ProviderConnectionId = connectionId, Model = model, InputPerMillion = rate,
                OutputPerMillion = rate
            });
        await db.SaveChangesAsync();
        return new() { Connection = connectionId, Profile = profile.ProfileId };
    }
}
