using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Audit;
using Corfedo.Ai.Prompts;
using Corfedo.Ai.Runs;
using Corfedo.Ai.Spending;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Ai.Profiles;

public sealed class ListAiProfilesHandler(CorfedoDbContext db) : IOperationHandler<ListAiProfilesRequest, ListAiProfilesResponse>
{
    public async ValueTask<ListAiProfilesResponse> Handle(ListAiProfilesRequest request, CancellationToken cancellationToken)
    {
        var rows = await (from profile in db.AgentProfiles.AsNoTracking()
                          join version in db.AgentProfileVersions.AsNoTracking()
                              on new { profile.TenantId, profile.ProfileId, Version = profile.CurrentVersion } equals new { version.TenantId, version.ProfileId, version.Version }
                          where !profile.IsDeleted
                          orderby profile.Name
                          select new { profile, version }).ToArrayAsync(cancellationToken);
        var groups = (await (from profileGroup in db.AgentProfileGroups.AsNoTracking()
                             join @group in db.Groups.AsNoTracking() on profileGroup.GroupId equals @group.GroupId
                             select new { profileGroup.ProfileId, Group = new AiProfileGroup { GroupId = @group.GroupId, Name = @group.Name } })
            .ToArrayAsync(cancellationToken)).ToLookup(x => x.ProfileId, x => x.Group);
        var defaultProfile = await ProfileViews.DefaultAsync(db, cancellationToken);
        return new()
        {
            Profiles = rows.Select(x => ProfileViews.Of(x.profile, x.version, groups[x.profile.ProfileId], x.profile.ProfileId == defaultProfile)).ToArray()
        };
    }
}

/// <summary>The profiles the caller may start runs with; over a client channel with a switch only that channel's profile while its agent is on.</summary>
public sealed class ListAvailableAiProfilesHandler(CorfedoDbContext db, ICurrentActor invocation, RunProvenance provenance)
    : IOperationHandler<ListAvailableAiProfilesRequest, ListAvailableAiProfilesResponse>
{
    public async ValueTask<ListAvailableAiProfilesResponse> Handle(ListAvailableAiProfilesRequest request, CancellationToken cancellationToken)
    {
        var available = await ProfileAvailability.AvailableAsync(db, invocation.ActorId, cancellationToken);
        // The channel's profile is the one a run uses when it names none.
        var governed = ClientAgents.Governs(provenance.Origin);
        var channel = governed ? await ClientAgents.ProfileAsync(db, provenance.Origin, cancellationToken) : null;
        if (governed) available = available.Where(x => x.ProfileId == channel);
        var rows = await (from profile in available
                          join version in db.AgentProfileVersions.AsNoTracking()
                              on new { profile.TenantId, profile.ProfileId, Version = profile.CurrentVersion } equals new { version.TenantId, version.ProfileId, version.Version }
                          join connection in db.AiProviderConnections.AsNoTracking() on version.ProviderConnectionId equals connection.ProviderConnectionId
                          orderby profile.Name
                          select new
                          {
                              profile.ProfileId, profile.Name, version.Version, version.Description, version.Model, version.Settings.Tools,
                              Usable = connection.Enabled && !connection.IsDeleted
                          })
            .ToArrayAsync(cancellationToken);
        var defaultProfile = governed ? channel : await ProfileViews.DefaultAsync(db, cancellationToken);
        return new()
        {
            Profiles = rows.Select(x => new AiAvailableProfile
            {
                ProfileId = x.ProfileId, Name = x.Name, Version = x.Version, Description = x.Description, Model = x.Model, Tools = x.Tools,
                IsDefault = x.ProfileId == defaultProfile, Usable = x.Usable
            }).ToArray()
        };
    }
}

public sealed class CreateAiProfileHandler(CorfedoDbContext db, ICurrentActor invocation, TimeProvider time, AuditLog audit,
    AuditSource source)
    : IOperationHandler<CreateAiProfileRequest, CreateAiProfileResponse>
{
    public async ValueTask<CreateAiProfileResponse> Handle(CreateAiProfileRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await AiConfigurationLock.AcquireAsync(db, invocation.TenantId, cancellationToken);
        await ProfileViews.RequireValidAsync(db, request.Settings, request.GroupIds, cancellationToken);
        var now = time.GetUtcNow();
        var profile = new AgentProfile
        {
            ProfileId = Guid.NewGuid(), TenantId = invocation.TenantId, Name = request.Name, Availability = (AgentProfileAvailability)request.Availability,
            CreatedAt = now
        };
        var version = ProfileViews.Version(profile, 1, request.Settings, invocation.ActorId, now);
        db.AgentProfiles.Add(profile);
        db.AgentProfileVersions.Add(version);
        db.AgentProfileGroups.AddRange(request.GroupIds.Select(x => new AgentProfileGroup { TenantId = profile.TenantId, ProfileId = profile.ProfileId, GroupId = x }));
        audit.Append(db, source, AuditActions.AiProfileCreated.For(ProfileViews.Subject(profile), new() { Version = version.Version }).WithTime(now));
        await ProfileViews.SaveAsync(db, cancellationToken);
        await ModelPricing.RequireAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Profile = await ProfileViews.ViewAsync(db, profile, version, request.GroupIds, cancellationToken) };
    }
}

/// <summary>
/// Saves a profile under its revision: a changed name or changed settings publish the next version, a changed availability replaces its
/// groups, and both commit together, so new settings never apply without the availability saved with them.
/// </summary>
public sealed class UpdateAiProfileHandler(CorfedoDbContext db, ICurrentActor invocation, TimeProvider time, AuditLog audit, AuditSource source)
    : IOperationHandler<UpdateAiProfileRequest, UpdateAiProfileResponse>
{
    public async ValueTask<UpdateAiProfileResponse> Handle(UpdateAiProfileRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await AiConfigurationLock.AcquireAsync(db, invocation.TenantId, cancellationToken);
        var profile = await ProfileViews.LockAsync(db, invocation.TenantId, request.ProfileId, request.ExpectedRevision, cancellationToken);
        await ProfileViews.RequireValidAsync(db, request.Settings, request.GroupIds, cancellationToken);
        var version = await db.AgentProfileVersions.AsNoTracking()
            .SingleAsync(x => x.ProfileId == profile.ProfileId && x.Version == profile.CurrentVersion, cancellationToken);
        var groups = await db.AgentProfileGroups.AsNoTracking().Where(x => x.ProfileId == profile.ProfileId).Select(x => x.GroupId).ToArrayAsync(cancellationToken);
        var now = time.GetUtcNow();
        var published = request.Name != profile.Name || !ProfileViews.Same(version, request.Settings);
        if (published)
        {
            profile.Name = request.Name;
            profile.CurrentVersion++;
            version = ProfileViews.Version(profile, profile.CurrentVersion, request.Settings, invocation.ActorId, now);
            db.AgentProfileVersions.Add(version);
            audit.Append(db, source, AuditActions.AiProfileVersionPublished.For(ProfileViews.Subject(profile), new() { Version = version.Version }).WithTime(now));
        }
        var availability = (AgentProfileAvailability)request.Availability;
        var regrouped = availability != profile.Availability || !groups.Order().SequenceEqual(request.GroupIds.Order());
        if (regrouped)
        {
            await db.AgentProfileGroups.Where(x => x.ProfileId == profile.ProfileId).ExecuteDeleteAsync(cancellationToken);
            db.AgentProfileGroups.AddRange(request.GroupIds.Select(x => new AgentProfileGroup { TenantId = profile.TenantId, ProfileId = profile.ProfileId, GroupId = x }));
            profile.Availability = availability;
            groups = [.. request.GroupIds];
            audit.Append(db, source, AuditActions.AiProfileAvailabilityChanged.For(ProfileViews.Subject(profile), new()
            {
                AllMembers = request.Availability == AiProfileAvailability.AllMembers, Groups = request.GroupIds.Count
            }).WithTime(now));
        }
        if (published || regrouped)
        {
            profile.Revision++;
            await ProfileViews.SaveAsync(db, cancellationToken);
            await ModelPricing.RequireAsync(db, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        return new() { Profile = await ProfileViews.ViewAsync(db, profile, version, groups, cancellationToken) };
    }
}

public sealed class DeleteAiProfileHandler(CorfedoDbContext db, ICurrentActor invocation, AuditLog audit, AuditSource source)
    : IOperationHandler<DeleteAiProfileRequest, DeleteAiProfileResponse>
{
    public async ValueTask<DeleteAiProfileResponse> Handle(DeleteAiProfileRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await AiConfigurationLock.AcquireAsync(db, invocation.TenantId, cancellationToken);
        var profile = await ProfileViews.LockAsync(db, invocation.TenantId, request.ProfileId, request.ExpectedRevision, cancellationToken);
        profile.IsDeleted = true;
        profile.Revision++;
        audit.Append(db, source, AuditActions.AiProfileDeleted.For(ProfileViews.Subject(profile)));
        await db.SaveChangesAsync(cancellationToken);
        await db.AiTenantSettings.Where(x => x.DefaultProfileId == profile.ProfileId)
            .ExecuteUpdateAsync(x => x.SetProperty(s => s.DefaultProfileId, (Guid?)null).SetProperty(s => s.Revision, s => s.Revision + 1), cancellationToken);
        // A client channel whose profile is deleted turns its agent off.
        await db.AiTenantSettings.Where(x => x.ApiAgentProfileId == profile.ProfileId)
            .ExecuteUpdateAsync(x => x.SetProperty(s => s.ApiAgentProfileId, (Guid?)null).SetProperty(s => s.ApiAgentEnabled, false)
                .SetProperty(s => s.Revision, s => s.Revision + 1), cancellationToken);
        await db.AiTenantSettings.Where(x => x.McpAgentProfileId == profile.ProfileId)
            .ExecuteUpdateAsync(x => x.SetProperty(s => s.McpAgentProfileId, (Guid?)null).SetProperty(s => s.McpAgentEnabled, false)
                .SetProperty(s => s.Revision, s => s.Revision + 1), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { ProfileId = profile.ProfileId };
    }
}

public sealed class SetAiDefaultProfileHandler(CorfedoDbContext db, ICurrentActor invocation, AuditLog audit, AuditSource source)
    : IOperationHandler<SetAiDefaultProfileRequest, SetAiDefaultProfileResponse>
{
    public async ValueTask<SetAiDefaultProfileResponse> Handle(SetAiDefaultProfileRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await AiConfigurationLock.AcquireAsync(db, invocation.TenantId, cancellationToken);
        var settings = await TenantAiSettings.LockAsync(db, invocation.TenantId, request.ExpectedRevision, cancellationToken);
        var profile = request.ProfileId is { } id
            ? await db.AgentProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.ProfileId == id && !x.IsDeleted, cancellationToken)
                ?? throw new OperationFailure(FailureCode.NotFound, "The profile does not exist.")
            : null;
        if (settings.DefaultProfileId != request.ProfileId)
        {
            var entry = AuditActions.AiDefaultProfileChanged.For(AuditRef.Tenant(invocation.TenantId), new() { PreviousProfile = settings.DefaultProfileId });
            settings.DefaultProfileId = request.ProfileId;
            settings.Revision++;
            audit.Append(db, source, profile is null ? entry : entry.With(AuditReferenceRole.Profile, ProfileViews.Subject(profile)));
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new() { Revision = settings.Revision };
    }
}

internal static class ProfileViews
{
    public static Task<Guid?> DefaultAsync(CorfedoDbContext db, CancellationToken cancellationToken) =>
        db.AiTenantSettings.AsNoTracking().Select(x => x.DefaultProfileId).SingleOrDefaultAsync(cancellationToken);

    public static async Task<AiProfileView> ViewAsync(CorfedoDbContext db, AgentProfile profile, AgentProfileVersion version, IReadOnlyList<Guid> groups,
        CancellationToken cancellationToken)
    {
        var named = await db.Groups.AsNoTracking().Where(x => groups.Contains(x.GroupId))
            .Select(x => new AiProfileGroup { GroupId = x.GroupId, Name = x.Name }).ToArrayAsync(cancellationToken);
        return Of(profile, version, named, await DefaultAsync(db, cancellationToken) == profile.ProfileId);
    }

    public static async Task<AgentProfile> LockAsync(CorfedoDbContext db, Guid tenantId, Guid id, long expectedRevision, CancellationToken cancellationToken)
    {
        var profile = await db.AgentProfiles.FromSqlInterpolated(
                $"SELECT * FROM ai.profiles WHERE \"TenantId\" = {tenantId} AND \"ProfileId\" = {id} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        if (profile is null || profile.IsDeleted) throw new OperationFailure(FailureCode.NotFound, "The profile does not exist.");
        return profile.Revision == expectedRevision ? profile
            : throw new OperationFailure(FailureCode.RevisionChanged, "The profile changed. Reload before changing it.");
    }

    /// <summary>
    /// A version's connection exists in the tenant, its tools are profile tools and its groups are current groups. Writers of versions
    /// check <see cref="ModelPricing"/> after saving.
    /// </summary>
    public static async Task RequireValidAsync(CorfedoDbContext db, AiProfileSettings settings, IReadOnlyList<Guid> groups, CancellationToken cancellationToken)
    {
        if (settings.Tools.Any(tool => !CoreTools.ProfileTools.Contains(tool)))
            throw new OperationFailure(FailureCode.InvalidArgument, $"Profile tools are among: {string.Join(", ", CoreTools.ProfileTools)}.");
        if (!await db.AiProviderConnections.AnyAsync(x => x.ProviderConnectionId == settings.ProviderConnectionId && !x.IsDeleted, cancellationToken))
            throw new OperationFailure(FailureCode.NotFound, "The provider connection does not exist.");
        await RequireGroupsAsync(db, groups, cancellationToken);
    }

    public static async Task RequireGroupsAsync(CorfedoDbContext db, IReadOnlyList<Guid> groups, CancellationToken cancellationToken)
    {
        if (groups.Count != 0 && await db.Groups.CountAsync(x => groups.Contains(x.GroupId), cancellationToken) != groups.Count)
            throw new OperationFailure(FailureCode.NotFound, "A group does not exist.");
    }

    public static AgentProfileVersion Version(AgentProfile profile, int number, AiProfileSettings settings, Guid actor, DateTimeOffset now) => new()
    {
        TenantId = profile.TenantId, ProfileId = profile.ProfileId, Version = number, Description = settings.Description,
        ProviderConnectionId = settings.ProviderConnectionId, Model = settings.Model, SubagentModel = settings.SubagentModel,
        Instructions = settings.Instructions, CreatedByActorId = actor, CreatedAt = now,
        Settings = new()
        {
            Tools = [.. CoreTools.ProfileTools.Where(settings.Tools.Contains)], ModelCallBudget = settings.ModelCallBudget,
            ToolCallsPerResponse = settings.ToolCallsPerResponse, ScriptCallsPerRun = settings.ScriptCallsPerRun, OutputTokensPerCall = settings.OutputTokensPerCall,
            RunDeadlineSeconds = settings.RunDeadlineSeconds, MaximumDepth = settings.MaximumSubagentDepth, MaximumFanOut = settings.MaximumSubagentFanOut,
            ContextThresholdPercent = settings.ContextThresholdPercent, CostCap = settings.CostCap
        }
    };

    public static AiProfileView Of(AgentProfile profile, AgentProfileVersion version, IEnumerable<AiProfileGroup> groups, bool isDefault) => new()
    {
        ProfileId = profile.ProfileId, Name = profile.Name, Availability = (AiProfileAvailability)profile.Availability,
        Groups = groups.OrderBy(x => x.Name.ToLowerInvariant(), StringComparer.Ordinal).ThenBy(x => x.GroupId).ToArray(), Version = version.Version, Revision = profile.Revision, IsDefault = isDefault,
        Settings = Settings(version)
    };

    public static AiProfileSettings Settings(AgentProfileVersion version) => new()
    {
        Description = version.Description, ProviderConnectionId = version.ProviderConnectionId, Model = version.Model,
        SubagentModel = version.SubagentModel, Instructions = version.Instructions, Tools = version.Settings.Tools,
        ModelCallBudget = version.Settings.ModelCallBudget, ToolCallsPerResponse = version.Settings.ToolCallsPerResponse,
        ScriptCallsPerRun = version.Settings.ScriptCallsPerRun,
        OutputTokensPerCall = version.Settings.OutputTokensPerCall, RunDeadlineSeconds = version.Settings.RunDeadlineSeconds,
        MaximumSubagentDepth = version.Settings.MaximumDepth, MaximumSubagentFanOut = version.Settings.MaximumFanOut,
        ContextThresholdPercent = version.Settings.ContextThresholdPercent, CostCap = version.Settings.CostCap
    };

    private static readonly string[] NoTools = [];

    /// <summary>Whether <paramref name="settings"/> would publish a version equal to <paramref name="version"/>; tools compare as a set.</summary>
    public static bool Same(AgentProfileVersion version, AiProfileSettings settings) =>
        Settings(version) with { Tools = NoTools } == settings with { Tools = NoTools }
        && version.Settings.Tools.SequenceEqual(CoreTools.ProfileTools.Where(settings.Tools.Contains));

    public static AuditRef Subject(AgentProfile profile) => AuditRef.AiProfile(profile.ProfileId, profile.Name);

    public static async Task SaveAsync(CorfedoDbContext db, CancellationToken cancellationToken)
    {
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException error) when (error.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        { throw new OperationFailure(FailureCode.AlreadyExists, "A profile with this name exists."); }
    }
}
