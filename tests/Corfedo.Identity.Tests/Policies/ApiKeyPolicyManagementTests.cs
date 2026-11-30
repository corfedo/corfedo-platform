using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Data.Entities.System;
using Corfedo.Identity.ApiKeys;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Corfedo.Contracts.Access;
using Corfedo.Testing.Application.Execution;
using Corfedo.Testing.Audit;

namespace Corfedo.Identity.Tests.Policies;

[Trait("Category", "Integration")]
public sealed class ApiKeyPolicyManagementTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Tenant_policy_preserves_interactive_settings_reports_defaults_and_requires_current_revision()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var installation = new ApiKeyLimits { PersonalKeysEnabledByDefault = false,
            PersonalDefaultLifetime = TimeSpan.FromDays(60), PersonalMaximumLifetime = TimeSpan.FromDays(180) };
        await using (var db = fixture.SystemDb())
        {
            db.ClientPolicies.Add(new() { TenantId = fixture.OtherTenant, PersonalApiKeys = ApiKeyPolicySetting.Disabled });
            await db.SaveChangesAsync(Ct);
        }
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register, configuration: new Dictionary<string, string?> { ["Identity:ApiKeys:PersonalKeysEnabledByDefault"] = "false", ["Identity:ApiKeys:PersonalDefaultLifetime"] = "60.00:00:00", ["Identity:ApiKeys:PersonalMaximumLifetime"] = "180.00:00:00" });
        var gateway = transport.Local;
        var initial = (await gateway.InvokeAsync(new GetApiKeyPolicyRequest(), fixture.Authority, Ct)).Policy;
        Assert.Equal(0, initial.Revision); Assert.Equal(TenantApiKeySetting.Inherit, initial.PersonalApiKeys); Assert.False(initial.PersonalKeysEnabled);
        Assert.Null(initial.ServiceMaximumLifetime); Assert.Null(initial.PersonalMaxLifetimeDays);
        Assert.Equal(TimeSpan.FromDays(60), initial.InstallationDefaults.DefaultLifetime);
        Assert.Equal(TimeSpan.FromDays(180), initial.InstallationDefaults.MaximumLifetime); Assert.False(initial.InstallationDefaults.Enabled);
        var request = new SetTenantApiKeyPolicyRequest { PersonalApiKeys = TenantApiKeySetting.Enabled, PersonalMaxLifetimeDays = 10,
            ServiceMaxLifetimeDays = 20, ExpectedRevision = 0 };
        var created = (await gateway.InvokeAsync(request, fixture.Authority, Ct)).Policy;
        Assert.Equal(1, created.Revision); Assert.True(created.PersonalKeysEnabled); Assert.Equal(10, created.PersonalMaxLifetimeDays);
        Assert.Equal(TimeSpan.FromDays(10), created.PersonalDefaultLifetime); Assert.Equal(TimeSpan.FromDays(10), created.PersonalMaximumLifetime);
        Assert.Equal(TimeSpan.FromDays(20), created.ServiceMaximumLifetime);
        Assert.Equal(created, (await gateway.InvokeAsync(new GetApiKeyPolicyRequest(), fixture.Authority, Ct)).Policy);
        Assert.Equal(FailureCode.RevisionChanged, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(request, fixture.Authority, Ct))).Code);
        await using (var db = fixture.TenantDb())
        {
            var policy = await db.ClientPolicies.SingleAsync(Ct); policy.MaxAuthenticationAgeSeconds = 100; policy.RequiredAuthenticationMethod = "mfa";
            await db.SaveChangesAsync(Ct);
        }
        var reset = (await gateway.InvokeAsync(request with { PersonalApiKeys = TenantApiKeySetting.Inherit,
            PersonalMaxLifetimeDays = null, ServiceMaxLifetimeDays = null, ExpectedRevision = created.Revision }, fixture.Authority, Ct)).Policy;
        Assert.Equal(2, reset.Revision); Assert.False(reset.PersonalKeysEnabled); Assert.Null(reset.ServiceMaximumLifetime);
        Assert.Equal(installation.PersonalMaximumLifetime, reset.PersonalMaximumLifetime);
        await using var check = fixture.TenantDb();
        Assert.Equal(100, (await check.ClientPolicies.SingleAsync(Ct)).MaxAuthenticationAgeSeconds);
        Assert.Equal("mfa", (await check.ClientPolicies.SingleAsync(Ct)).RequiredAuthenticationMethod);
        Assert.Equal([
                """{"personalApiKeys":{"from":"inherit","to":"enabled"},"personalMaxLifetimeDays":{"from":null,"to":10},"serviceMaxLifetimeDays":{"from":null,"to":20}}""",
                """{"personalApiKeys":{"from":"enabled","to":"inherit"},"personalMaxLifetimeDays":{"from":10,"to":null},"serviceMaxLifetimeDays":{"from":20,"to":null}}"""],
            (await check.AuditEvents.Where(x => x.Action == "oauth.api_key_policy.changed" && x.SubjectKey == fixture.Tenant.ToString("D") && x.ActorId == fixture.Actor)
                .OrderBy(x => x.CreatedAt).Select(x => x.Detail).ToArrayAsync(Ct)).Select(AuditJson.Canonical));
        // Each policy write announces tenant access, so cached credential policy refreshes, without advancing its revision.
        Assert.Equal(1, (await check.TenantAccessStates.SingleAsync(Ct)).Revision);
        await using var system = fixture.SystemDb();
        Assert.Equal(new long[] { 1, 1 }, await system.ChangeFeed.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess])
            .Where(x => x.Kind == ChangeKind.TenantAccess && x.TenantId == fixture.Tenant && x.Key == null).OrderBy(x => x.Revision).Select(x => x.Revision).ToArrayAsync(Ct));
        Assert.Equal(1, (await system.ClientPolicies.IgnoreQueryFilters([CorfedoQueryFilters.TenantIsolation]).SingleAsync(x => x.TenantId == fixture.OtherTenant, Ct)).Revision);
        // A member edit against the access revision read before the policy writes does not conflict.
        Assert.Equal(2, (await gateway.InvokeAsync(new SetMemberApiKeyPolicyRequest { ActorId = fixture.OtherActor, PersonalApiKeys = PersonalApiKeyOverride.Denied,
            ExpectedAccessRevision = 1 }, fixture.Authority, Ct)).AccessRevision);
    }

    [Fact]
    public async Task Policy_permissions_validation_and_user_only_overrides_are_enforced()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var gateway = transport.Local;
        var member = ClientConnectionSeed.MemberAuthority(fixture);
        var readOnly = fixture.Authority with { Permissions = new() { Tenant = TenantPermissions.ClientApplicationsRead } };
        var request = new SetTenantApiKeyPolicyRequest { PersonalApiKeys = TenantApiKeySetting.Enabled, ExpectedRevision = 0 };
        var memberRequest = new SetMemberApiKeyPolicyRequest { ActorId = fixture.OtherActor, PersonalApiKeys = PersonalApiKeyOverride.Denied, ExpectedAccessRevision = 1 };
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(new GetApiKeyPolicyRequest(), member, Ct))).Code);
        Assert.Equal(0, ((await gateway.InvokeAsync(new GetApiKeyPolicyRequest(), readOnly, Ct)).Policy).Revision);
        foreach (var caller in new[] { member, readOnly })
        {
            Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(request, caller, Ct))).Code);
            Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(memberRequest, caller, Ct))).Code);
        }
        foreach (var invalid in new[] { request with { PersonalMaxLifetimeDays = 0 }, request with { PersonalMaxLifetimeDays = 3651 },
            request with { ServiceMaxLifetimeDays = -1 }, request with { ServiceMaxLifetimeDays = 3651 },
            request with { PersonalApiKeys = (TenantApiKeySetting)99 }, request with { ExpectedRevision = -1 } })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(invalid, fixture.Authority, Ct))).Code);
        foreach (var invalid in new[] { memberRequest with { ActorId = Guid.Empty }, memberRequest with { PersonalApiKeys = (PersonalApiKeyOverride)99 }, memberRequest with { ExpectedAccessRevision = 0 } })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(invalid, fixture.Authority, Ct))).Code);
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(memberRequest with { ActorId = Guid.NewGuid() }, fixture.Authority, Ct))).Code);
        var foreign = Guid.NewGuid();
        await using (var db = fixture.SystemDb())
        {
            db.Actors.Add(new() { ActorId = foreign });
            db.Memberships.Add(new() { ActorId = foreign, TenantId = fixture.OtherTenant });
            await db.SaveChangesAsync(Ct);
        }
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(memberRequest with { ActorId = foreign }, fixture.Authority, Ct))).Code);
        var service = (await gateway.InvokeAsync(new CreateServiceAccountRequest { Name = "Target", TenantRoles = [], RepositoryReaderIds = [] }, fixture.Authority, Ct)).ServiceAccount;
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(memberRequest with
            { ActorId = service.ActorId, ExpectedAccessRevision = 2 }, fixture.Authority, Ct))).Code);
        await using var check = fixture.TenantDb(); Assert.Empty(await check.ClientPolicies.ToArrayAsync(Ct));
        Assert.Empty(await check.AuditEvents.Where(x => x.Action == "oauth.api_key_policy.changed" || x.Action == "oauth.member_api_key_policy.changed").ToArrayAsync(Ct));
    }

    [Fact]
    public async Task Member_override_advances_access_and_listing_and_effective_policy_reflect_it()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var gateway = transport.Local;
        var request = new SetMemberApiKeyPolicyRequest { ActorId = fixture.OtherActor, PersonalApiKeys = PersonalApiKeyOverride.Denied, ExpectedAccessRevision = 1 };
        var changed = await gateway.InvokeAsync(request, fixture.Authority, Ct);
        Assert.Equal(fixture.OtherActor, changed.ActorId); Assert.Equal(PersonalApiKeyOverride.Denied, changed.PersonalApiKeys); Assert.Equal(2, changed.AccessRevision);
        Assert.False(((await gateway.InvokeAsync(new GetPersonalApiKeyPolicyRequest(), ClientConnectionSeed.MemberAuthority(fixture), Ct)).Policy).Enabled);
        var listed = await gateway.InvokeAsync(new ListMembersRequest(), fixture.Authority, Ct);
        Assert.Equal(2, listed.AccessRevision); Assert.Equal(PersonalApiKeyOverride.Denied, Assert.Single(listed.Members, x => x.ActorId == fixture.OtherActor).PersonalApiKeys);
        Assert.Equal(FailureCode.RevisionChanged, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(request, fixture.Authority, Ct))).Code);
        Assert.Equal(changed, await gateway.InvokeAsync(request with { ExpectedAccessRevision = 2 }, fixture.Authority, Ct));
        var reset = await gateway.InvokeAsync(request with { PersonalApiKeys = PersonalApiKeyOverride.Allowed, ExpectedAccessRevision = 2 }, fixture.Authority, Ct);
        Assert.Equal(3, reset.AccessRevision); Assert.True(((await gateway.InvokeAsync(new GetPersonalApiKeyPolicyRequest(), ClientConnectionSeed.MemberAuthority(fixture), Ct)).Policy).Enabled);
        await using var check = fixture.TenantDb();
        Assert.Equal(2, await check.AuditEvents.CountAsync(x => x.Action == "oauth.member_api_key_policy.changed" && x.ActorId == fixture.Actor && x.SubjectKey == fixture.OtherActor.ToString("D"), Ct));
        Assert.Equal(2, await check.ChangeFeed.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).CountAsync(x => x.Kind == ChangeKind.MemberAccess && x.TenantId == fixture.Tenant
            && x.Key == fixture.OtherActor.ToString("D"), Ct));
    }

    [Fact]
    public async Task Concurrent_initial_policy_writes_have_exactly_one_winner()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var gateway = transport.Local;
        var request = new SetTenantApiKeyPolicyRequest { PersonalApiKeys = TenantApiKeySetting.Disabled, ExpectedRevision = 0 };
        async Task<string> Write()
        {
            try { await gateway.InvokeAsync(request, fixture.Authority, Ct); return "saved"; }
            catch (OperationFailure error) { return error.Code.PublicName(); }
        }
        Assert.Equal(["revision_changed", "saved"], (await Task.WhenAll(Write(), Write())).Order().ToArray());
        await using var db = fixture.TenantDb();
        Assert.Equal(1, (await db.ClientPolicies.SingleAsync(Ct)).Revision);
        Assert.Single(await db.AuditEvents.Where(x => x.Action == "oauth.api_key_policy.changed").ToArrayAsync(Ct));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Policy_audit_and_access_revision_roll_back_when_saving_fails(bool member)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var failure = new FailPolicySave();
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register, interceptor: failure);
        await InvocationFailures.InternalAsync<PolicySaveFailure>(async () =>
        {
            if (member) await transport.Local.InvokeAsync(new SetMemberApiKeyPolicyRequest { ActorId = fixture.OtherActor,
                PersonalApiKeys = PersonalApiKeyOverride.Denied, ExpectedAccessRevision = 1 }, fixture.Authority, Ct);
            else await transport.Local.InvokeAsync(new SetTenantApiKeyPolicyRequest { PersonalApiKeys = TenantApiKeySetting.Disabled, ExpectedRevision = 0 }, fixture.Authority, Ct);
        });
        Assert.True(failure.Fired);
        await using var db = fixture.TenantDb(); Assert.Empty(await db.ClientPolicies.ToArrayAsync(Ct)); Assert.Empty(await db.AuditEvents.ToArrayAsync(Ct));
        Assert.Equal(1, (await db.TenantAccessStates.SingleAsync(Ct)).Revision);
        Assert.Equal(MemberApiKeyPolicy.Inherit, (await db.Memberships.SingleAsync(x => x.ActorId == fixture.OtherActor, Ct)).PersonalApiKeys);
        Assert.Empty(await db.ChangeFeed.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).Where(x => x.TenantId == fixture.Tenant).ToArrayAsync(Ct));
    }
    private sealed class PolicySaveFailure : Exception;
    private sealed class FailPolicySave : SaveChangesInterceptor
    {
        public bool Fired { get; private set; }
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<AuditEvent>().Any(x => x.Entity.Action is "oauth.api_key_policy.changed" or "oauth.member_api_key_policy.changed"))
            { Fired = true; throw new PolicySaveFailure(); }
            return ValueTask.FromResult(result);
        }
    }
}
