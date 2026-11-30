using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Identity;
using Corfedo.Ai.Prompts;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Corfedo.Testing.Audit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Ai.Tests.Profiles;

[Trait("Category", "Integration")]
public sealed class AiProfileOperationsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Published_versions_are_immutable_and_every_change_is_audited()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var connection = await ConnectionAsync(host, fixture);
        var created = (await Invoke(host, new CreateAiProfileRequest
            { Name = "Default", Availability = AiProfileAvailability.AllMembers, Settings = Settings(connection) }, fixture.Authority)).Profile;
        var settings = Settings(connection) with { ModelCallBudget = 10, Tools = [CoreTools.Delegate, CoreTools.SearchCode] };
        var published = (await Invoke(host, Update(created, settings), fixture.Authority)).Profile;
        Assert.Equal(2, published.Version);
        Assert.Equal([CoreTools.SearchCode, CoreTools.Delegate], published.Settings.Tools);
        // list_repositories comes with every code tool and is not a profile choice.
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() =>
            Invoke(host, Update(published, Settings(connection) with { Tools = [CoreTools.ListRepositories] }), fixture.Authority))).Code);
        // Delegation is turned off by leaving out delegate; subagent depth and fan-out start at 1.
        foreach (var invalid in new[] { Settings(connection) with { MaximumSubagentDepth = 0 }, Settings(connection) with { MaximumSubagentFanOut = 0 } })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() =>
                Invoke(host, Update(published, invalid), fixture.Authority))).Code);
        Assert.Equal(FailureCode.RevisionChanged, (await Assert.ThrowsAsync<OperationFailure>(() =>
            Invoke(host, Update(created, Settings(connection)), fixture.Authority))).Code);
        // An unchanged save changes nothing; a changed availability alone keeps the version.
        var unchanged = (await Invoke(host, Update(published, settings), fixture.Authority)).Profile;
        Assert.Equal((2, published.Revision), (unchanged.Version, unchanged.Revision));
        var restricted = (await Invoke(host, Update(published, settings) with { Availability = AiProfileAvailability.Groups, GroupIds = [fixture.Group] },
            fixture.Authority)).Profile;
        Assert.Equal((2, published.Revision + 1), (restricted.Version, restricted.Revision));
        Assert.Equal([fixture.Group], restricted.Groups.Select(x => x.GroupId));
        // Settings and availability apply together: a group that does not exist leaves the settings unpublished too.
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host,
            Update(restricted, settings with { ModelCallBudget = 20 }) with { GroupIds = [Guid.NewGuid()] }, fixture.Authority))).Code);
        await Invoke(host, new DeleteAiProfileRequest { ProfileId = created.ProfileId, ExpectedRevision = restricted.Revision }, fixture.Authority);

        await using var db = fixture.TenantDb();
        Assert.Equal(new[] { 40, 10 }, await db.AgentProfileVersions.OrderBy(x => x.Version).Select(x => x.Settings.ModelCallBudget).ToArrayAsync(Ct));
        Assert.Equal(["ai.profile.created", "ai.profile.version.published", "ai.profile.availability.changed", "ai.profile.deleted"],
            await db.AuditEvents.Where(x => x.Action.StartsWith("ai.profile.")).OrderBy(x => x.CreatedAt).Select(x => x.Action).ToArrayAsync(Ct));
        Assert.Empty((await Invoke(host, new ListAiProfilesRequest(), fixture.Authority)).Profiles);
    }

    // Administrators and AI administrators (directly or through a group) use every profile; other members use profiles available to
    // all members or to one of their groups.
    [Theory]
    [InlineData("member", false)] [InlineData("group-member", true)] [InlineData("ai-administrator", true)] [InlineData("group-ai-administrator", true)]
    public async Task Profile_availability_follows_roles_and_groups(string state, bool groupProfile)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var all = await AiTestData.SeedAsync(fixture);
        var grouped = await AiTestData.SeedAsync(fixture, Corfedo.Data.Entities.Ai.AgentProfileAvailability.Groups, name: "Grouped");
        await using (var db = fixture.TenantDb())
        {
            var other = fixture.Group;
            db.AgentProfileGroups.Add(new() { TenantId = fixture.Tenant, ProfileId = grouped.Profile, GroupId = other });
            switch (state)
            {
                case "group-member": db.GroupMembers.Add(new() { TenantId = fixture.Tenant, GroupId = other, ActorId = fixture.OtherActor }); break;
                case "ai-administrator": db.ActorGrants.Add(new() { TenantId = fixture.Tenant, ActorId = fixture.OtherActor, Role = TenantRole.AiAdministrator }); break;
                case "group-ai-administrator":
                    db.GroupMembers.Add(new() { TenantId = fixture.Tenant, GroupId = other, ActorId = fixture.OtherActor });
                    db.GroupGrants.Add(new() { TenantId = fixture.Tenant, GroupId = other, Role = TenantRole.AiAdministrator });
                    break;
            }
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        var member = fixture.Authority with { ActorId = fixture.OtherActor };
        var available = (await Invoke(host, new ListAvailableAiProfilesRequest(), member)).Profiles.Select(x => x.ProfileId).ToArray();
        Assert.Equal(groupProfile ? [all.Profile, grouped.Profile] : [all.Profile], available);
        // The role also confers AiManage; group membership alone does not.
        if (state.EndsWith("ai-administrator", StringComparison.Ordinal)) await Invoke(host, new GetAiSettingsRequest(), member);
        else Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, new GetAiSettingsRequest(), member))).Code);
    }

    [Fact]
    public async Task Unpriced_models_cannot_be_selected_with_a_cost_cap_or_while_limits_are_enabled()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var connection = await ConnectionAsync(host, fixture);
        var capped = new CreateAiProfileRequest { Name = "Capped", Availability = AiProfileAvailability.AllMembers, Settings = Settings(connection) with { CostCap = 1m } };
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, capped, fixture.Authority))).Code);
        var plain = (await Invoke(host, capped with { Name = "Plain", Settings = Settings(connection) }, fixture.Authority)).Profile;
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() =>
            Invoke(host, new SetAiSpendingLimitsRequest { TenantMonthlyLimit = 10m, ExpectedRevision = 0 }, fixture.Authority))).Code);
        var provider = (await Invoke(host, new ListAiProvidersRequest(), fixture.Authority)).Providers.Single();
        await Invoke(host, new SetAiProviderPricesRequest
        {
            ProviderConnectionId = connection, ExpectedRevision = provider.Revision,
            Prices = [new() { Model = "claude-haiku-5-5", Tiers = [new() { FromInputTokens = 0, InputPerMillion = 1m, OutputPerMillion = 5m }] }]
        }, fixture.Authority);
        await Invoke(host, new SetAiSpendingLimitsRequest { TenantMonthlyLimit = 10m, ExpectedRevision = 0 }, fixture.Authority);
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() =>
            Invoke(host, Update(plain, Settings(connection) with { Model = "claude-opus-5-5" }), fixture.Authority))).Code);
        // A subagent model needs a price only where subagents can run.
        var subagent = Settings(connection) with { SubagentModel = "claude-opus-5-5" };
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, Update(plain, subagent), fixture.Authority))).Code);
        await Invoke(host, Update(plain, subagent with { Tools = [.. CoreTools.ProfileTools.Where(x => x != CoreTools.Delegate)] }), fixture.Authority);
        // Removing the selected model's price is rejected while limits apply.
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => Invoke(host, new SetAiProviderPricesRequest
            { ProviderConnectionId = connection, Prices = [], ExpectedRevision = provider.Revision + 1 }, fixture.Authority))).Code);
    }

    // The default is marked only in lists the actor sees: a member outside a restricted default's groups gets no default. Deleting the default
    // profile removes it with a new settings revision.
    [Fact]
    public async Task The_default_profile_never_reaches_members_without_access_and_deletion_clears_it()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var connection = await ConnectionAsync(host, fixture);
        var group = Guid.NewGuid();
        await using (var db = fixture.TenantDb())
        {
            db.Groups.Add(new() { GroupId = group, TenantId = fixture.Tenant, Name = "Platform" });
            await db.SaveChangesAsync(Ct);
        }
        var open = (await Invoke(host, new CreateAiProfileRequest { Name = "Open", Availability = AiProfileAvailability.AllMembers, Settings = Settings(connection) },
            fixture.Authority)).Profile;
        var restricted = (await Invoke(host, new CreateAiProfileRequest
            { Name = "Restricted", Availability = AiProfileAvailability.Groups, GroupIds = [group], Settings = Settings(connection) }, fixture.Authority)).Profile;
        var revision = (await Invoke(host, new SetAiDefaultProfileRequest { ProfileId = restricted.ProfileId, ExpectedRevision = 0 }, fixture.Authority)).Revision;

        Assert.Equal([(group, "Platform")], restricted.Groups.Select(x => (x.GroupId, x.Name)));
        var listed = (await Invoke(host, new ListAiProfilesRequest(), fixture.Authority)).Profiles;
        Assert.Equal(["Restricted"], listed.Where(x => x.IsDefault).Select(x => x.Name));
        Assert.Equal([(group, "Platform")], listed.Single(x => x.ProfileId == restricted.ProfileId).Groups.Select(x => (x.GroupId, x.Name)));
        Assert.Empty(listed.Single(x => x.ProfileId == open.ProfileId).Groups);
        var member = fixture.Authority with { ActorId = fixture.OtherActor };
        var available = (await Invoke(host, new ListAvailableAiProfilesRequest(), member)).Profiles;
        Assert.Equal([(open.ProfileId, false)], available.Select(x => (x.ProfileId, x.IsDefault)));
        Assert.Equal(FailureCode.RevisionChanged, (await Assert.ThrowsAsync<OperationFailure>(() =>
            Invoke(host, new SetAiDefaultProfileRequest { ProfileId = open.ProfileId, ExpectedRevision = 0 }, fixture.Authority))).Code);
        revision = (await Invoke(host, new SetAiDefaultProfileRequest { ProfileId = open.ProfileId, ExpectedRevision = revision }, fixture.Authority)).Revision;
        revision = (await Invoke(host, new SetAiDefaultProfileRequest { ProfileId = restricted.ProfileId, ExpectedRevision = revision }, fixture.Authority)).Revision;

        await Invoke(host, new DeleteAiProfileRequest { ProfileId = restricted.ProfileId, ExpectedRevision = restricted.Revision }, fixture.Authority);
        var settings = await Invoke(host, new GetAiSettingsRequest(), fixture.Authority);
        Assert.Null(settings.DefaultProfileId);
        Assert.Equal(revision + 1, settings.Revision);
        await using var check = fixture.TenantDb();
        Assert.Equal(["{}", $$"""{"previousProfile":"{{restricted.ProfileId}}"}""", $$"""{"previousProfile":"{{open.ProfileId}}"}"""],
            (await check.AuditEvents.Where(x => x.Action == "ai.profile.default.changed").OrderBy(x => x.CreatedAt).Select(x => x.Detail).ToArrayAsync(Ct))
                .Select(AuditJson.Canonical));
    }

    // A profile on a disabled provider stays listed for its members but cannot start runs; overrides list the actor's name and kind.
    [Fact]
    public async Task Profiles_on_disabled_providers_are_unusable_and_overrides_carry_names()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var provider = (await Invoke(host, new CreateAiProviderRequest { Name = "Anthropic", Settings = new AnthropicConnectionSettings(),
            Credential = new AiApiKeyCredentialInput { Key = "sk" } }, fixture.Authority)).Provider;
        var profile = (await Invoke(host, new CreateAiProfileRequest
            { Name = "Open", Availability = AiProfileAvailability.AllMembers, Settings = Settings(provider.ProviderConnectionId) }, fixture.Authority)).Profile;
        await Invoke(host, new ChangeAiProviderRequest
            { ProviderConnectionId = provider.ProviderConnectionId, Name = provider.Name, Enabled = false, ExpectedRevision = provider.Revision }, fixture.Authority);
        var member = fixture.Authority with { ActorId = fixture.OtherActor };
        Assert.False(Assert.Single((await Invoke(host, new ListAvailableAiProfilesRequest(), member)).Profiles).Usable);

        await using (var db = fixture.TenantDb())
        {
            (await db.Memberships.SingleAsync(x => x.ActorId == fixture.OtherActor, Ct)).DisplayName = "Ada Lovelace";
            await db.SaveChangesAsync(Ct);
        }
        await Invoke(host, new SetAiProviderPricesRequest
        {
            ProviderConnectionId = provider.ProviderConnectionId, ExpectedRevision = provider.Revision + 1,
            Prices = [new() { Model = "claude-haiku-5-5", Tiers = [new() { FromInputTokens = 0, InputPerMillion = 1m, OutputPerMillion = 5m }] }]
        }, fixture.Authority);
        await Invoke(host, new SetAiActorLimitRequest { ActorId = fixture.OtherActor, MonthlyLimit = 5m }, fixture.Authority);
        var limit = Assert.Single((await Invoke(host, new ListAiActorLimitsRequest(), fixture.Authority)).Overrides);
        Assert.Equal((fixture.OtherActor, "Ada Lovelace", false), (limit.ActorId, limit.DisplayName, limit.ServiceAccount));
    }

    private static UpdateAiProfileRequest Update(AiProfileView profile, AiProfileSettings settings) => new()
    {
        ProfileId = profile.ProfileId, Name = profile.Name, Settings = settings, Availability = profile.Availability,
        GroupIds = [.. profile.Groups.Select(x => x.GroupId)], ExpectedRevision = profile.Revision
    };

    private static AiProfileSettings Settings(Guid connection) => new() { ProviderConnectionId = connection, Model = "claude-haiku-5-5", Tools = [.. CoreTools.ProfileTools] };

    private static async Task<Guid> ConnectionAsync(IHost host, IdentityFixture fixture) =>
        (await Invoke(host, new CreateAiProviderRequest { Name = "Anthropic", Settings = new AnthropicConnectionSettings(),
            Credential = new AiApiKeyCredentialInput { Key = "sk" } }, fixture.Authority)).Provider.ProviderConnectionId;

    private static async Task<TResponse> Invoke<TResponse>(IHost host, IOperation<TResponse> request, InvocationAuthority authority) =>
        await host.Services.GetRequiredService<OperationInvoker>().InvokeAsync(request, new TrustedInvocation(AccessTransport.TestSender(), authority), Ct);

    private static async Task<IHost> StartAsync(IdentityFixture fixture)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway, profile: AccessTestHost.GatewayAndAiApi);
        await host.StartAsync(Ct);
        return host;
    }
}
