using Corfedo.Contracts.Identity;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Identity.OAuth.Validation;
using Corfedo.Identity.ApiKeys;
using Corfedo.Testing.Identity;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.Tests.Policies;

[Trait("Category", "Integration")]
public sealed class ApiKeyPolicyTests
{
    [Fact]
    public async Task A_member_reads_only_their_effective_policy_through_the_shared_resolver()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await IdentityFixture.CreateAsync();
        var installation = new ApiKeyLimits { PersonalKeysEnabledByDefault = false,
            PersonalDefaultLifetime = TimeSpan.FromDays(60), PersonalMaximumLifetime = TimeSpan.FromDays(180) };
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register,
            configuration: new Dictionary<string, string?> { ["Identity:ApiKeys:PersonalKeysEnabledByDefault"] = "false", ["Identity:ApiKeys:PersonalDefaultLifetime"] = "60.00:00:00", ["Identity:ApiKeys:PersonalMaximumLifetime"] = "180.00:00:00" });
        var gateway = transport.Local;
        var caller = fixture.Authority with { Permissions = DelegatedPermissions.None };
        var defaults = (await gateway.InvokeAsync(new GetPersonalApiKeyPolicyRequest(), caller, ct)).Policy;
        Assert.False(defaults.Enabled);
        Assert.Equal(installation.PersonalDefaultLifetime, defaults.DefaultLifetime);
        Assert.Equal(installation.PersonalMaximumLifetime, defaults.MaximumLifetime);
        await using (var db = fixture.SystemDb())
        {
            db.ClientPolicies.Add(new() { TenantId = fixture.Tenant, PersonalApiKeys = ApiKeyPolicySetting.Enabled,
                PersonalApiKeyMaxLifetimeSeconds = 10 * 86400 });
            db.Memberships.Add(new() { TenantId = fixture.Tenant, ActorId = fixture.OtherActor, PersonalApiKeys = MemberApiKeyPolicy.Denied });
            db.ClientPolicies.Add(new() { TenantId = fixture.OtherTenant, PersonalApiKeys = ApiKeyPolicySetting.Disabled,
                PersonalApiKeyMaxLifetimeSeconds = 86400 });
            await db.SaveChangesAsync(ct);
        }
        var tenant = (await gateway.InvokeAsync(new GetPersonalApiKeyPolicyRequest(), caller, ct)).Policy;
        Assert.True(tenant.Enabled);
        Assert.Equal(TimeSpan.FromDays(10), tenant.DefaultLifetime);
        Assert.Equal(TimeSpan.FromDays(10), tenant.MaximumLifetime);
        await using (var db = fixture.TenantDb())
        {
            (await db.Memberships.SingleAsync(x => x.ActorId == fixture.Actor, ct)).PersonalApiKeys = MemberApiKeyPolicy.Denied;
            await db.SaveChangesAsync(ct);
        }
        Assert.False(((await gateway.InvokeAsync(new GetPersonalApiKeyPolicyRequest(), caller, ct)).Policy).Enabled);
        await using (var db = fixture.TenantDb())
        {
            (await db.ClientPolicies.SingleAsync(ct)).PersonalApiKeys = ApiKeyPolicySetting.Disabled;
            (await db.ClientPolicies.SingleAsync(ct)).Revision++;
            (await db.Memberships.SingleAsync(x => x.ActorId == fixture.Actor, ct)).PersonalApiKeys = MemberApiKeyPolicy.Allowed;
            await db.SaveChangesAsync(ct);
        }
        Assert.True(((await gateway.InvokeAsync(new GetPersonalApiKeyPolicyRequest(), caller, ct)).Policy).Enabled);
        Assert.Empty(typeof(GetPersonalApiKeyPolicyRequest).GetProperties());
    }

    [Fact]
    public async Task Service_account_callers_cannot_read_personal_key_policy()
    {
        await using var fixture = await IdentityFixture.CreateAsync(ActorKind.ServiceAccount);
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var gateway = transport.Local;
        var failure = await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(new GetPersonalApiKeyPolicyRequest(),
            fixture.Authority, TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.PermissionDenied, failure.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Personal_policy_denies_creation_issuance_and_the_existing_token_then_restores_it(bool memberOverride)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var world = await OAuthWorld.CreateAsync();
        using var signing = new ApiKeySigningKey();
        using var proof = new DpopKey();
        var personal = await ApiKeyWorld.CreateAsync(world, "Personal", world.Identity.Tenant, signing, world.Identity.Actor,
            expiresAt: DateTimeOffset.UtcNow.AddDays(30));
        var serviceAccount = await ApiKeyWorld.CreateAsync(world, "Service account", world.Identity.Tenant, signing);
        var issuer = await world.StartIssuerAsync();
        using var tokenClient = issuer.Client();
        var personalToken = await OAuthClient.AssertionAsync(tokenClient, personal.ClientId, signing.Assertion(personal.ClientId), proofKey: proof);
        var serviceToken = await OAuthClient.AssertionAsync(tokenClient, serviceAccount.ClientId, signing.Assertion(serviceAccount.ClientId), proofKey: proof);
        Assert.True(personalToken.Succeeded, personalToken.Error); Assert.True(serviceToken.Succeeded, serviceToken.Error);
        var api = await world.StartApiAsync();
        using var personalReader = proof.Client(api, personalToken.AccessToken!);
        using var serviceReader = proof.Client(api, serviceToken.AccessToken!);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await personalReader.GetAsync("/api/v1/connection", ct)).StatusCode);
        await using (var db = world.Identity.SystemDb())
        {
            db.ClientPolicies.Add(new() { TenantId = world.Identity.Tenant,
                PersonalApiKeys = memberOverride ? ApiKeyPolicySetting.Enabled : ApiKeyPolicySetting.Disabled });
            if (memberOverride)
                (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == world.Identity.Tenant && x.ActorId == world.Identity.Actor, ct))
                    .PersonalApiKeys = MemberApiKeyPolicy.Denied;
            // The tenant and member policy handlers announce their changes this way.
            Corfedo.Runtime.Changes.ChangeFeed.Record(db, Corfedo.Data.Entities.System.ChangeKind.TenantAccess, world.Identity.Tenant, (string?)null, 1);
            await db.SaveChangesAsync(ct);
        }
        await api.WaitForFeedAsync();
        var creation = await Assert.ThrowsAsync<Corfedo.Contracts.Execution.OperationFailure>(() => ApiKeyWorld.CreateAsync(world,
            "Denied", world.Identity.Tenant, signing, world.Identity.Actor, expiresAt: DateTimeOffset.UtcNow.AddDays(30)));
        Assert.Equal(FailureCode.PermissionDenied, creation.Code);
        Assert.NotNull((await OAuthClient.AssertionAsync(tokenClient, personal.ClientId, signing.Assertion(personal.ClientId), proofKey: proof)).Error);
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await personalReader.GetAsync("/api/v1/connection", ct)).StatusCode);
        Assert.True((await OAuthClient.AssertionAsync(tokenClient, serviceAccount.ClientId, signing.Assertion(serviceAccount.ClientId), proofKey: proof)).Succeeded);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await serviceReader.GetAsync("/api/v1/connection", ct)).StatusCode);
        await using (var db = world.Identity.SystemDb())
        {
            var connection = await db.ClientConnectionsInScope().SingleAsync(x => x.ClientConnectionId == personal.ClientConnectionId, ct);
            Assert.True(await db.ValidAuthorizationIds().ContainsAsync(connection.AuthorizationId, ct));
            var authority = await ClientConnectionAuthority.EvaluateAsync(db, connection, world.Settings().OAuth.Human, world.Settings().ApiKeys, DateTimeOffset.UtcNow, ct);
            Assert.Equal(ClientConnectionDenial.ApiKeysDisabled, authority.Denial);
            if (memberOverride)
                (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == world.Identity.Tenant && x.ActorId == world.Identity.Actor, ct))
                    .PersonalApiKeys = MemberApiKeyPolicy.Allowed;
            else
            {
                var policy = await db.ClientPolicies.IgnoreQueryFilters().SingleAsync(x => x.TenantId == world.Identity.Tenant, ct);
                policy.PersonalApiKeys = ApiKeyPolicySetting.Enabled;
                policy.Revision++;
            }
            Corfedo.Runtime.Changes.ChangeFeed.Record(db, Corfedo.Data.Entities.System.ChangeKind.TenantAccess, world.Identity.Tenant, (string?)null, 1);
            await db.SaveChangesAsync(ct);
        }
        await api.WaitForFeedAsync();
        Assert.Equal(System.Net.HttpStatusCode.OK, (await personalReader.GetAsync("/api/v1/connection", ct)).StatusCode);
        Assert.True((await OAuthClient.AssertionAsync(tokenClient, personal.ClientId, signing.Assertion(personal.ClientId), proofKey: proof)).Succeeded);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await serviceReader.GetAsync("/api/v1/connection", ct)).StatusCode);
    }

    [Theory]
    [InlineData(true, ApiKeyPolicySetting.Inherit, MemberApiKeyPolicy.Inherit, true)]
    [InlineData(false, ApiKeyPolicySetting.Inherit, MemberApiKeyPolicy.Inherit, false)]
    [InlineData(false, ApiKeyPolicySetting.Enabled, MemberApiKeyPolicy.Inherit, true)]
    [InlineData(true, ApiKeyPolicySetting.Disabled, MemberApiKeyPolicy.Inherit, false)]
    [InlineData(true, ApiKeyPolicySetting.Enabled, MemberApiKeyPolicy.Denied, false)]
    [InlineData(false, ApiKeyPolicySetting.Disabled, MemberApiKeyPolicy.Allowed, true)]
    public async Task Personal_authority_uses_member_then_tenant_then_installation_policy(bool installation, ApiKeyPolicySetting tenant,
        MemberApiKeyPolicy member, bool enabled)
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var key = await ClientConnectionSeed.ConnectionAsync(fixture, fixture.Actor, kind: ClientConnectionKind.ApiKey);
        await using (var db = fixture.TenantDb())
        {
            db.ClientPolicies.Add(new() { TenantId = fixture.Tenant, PersonalApiKeys = tenant });
            (await db.Memberships.SingleAsync(TestContext.Current.CancellationToken)).PersonalApiKeys = member;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await using var reader = fixture.TenantDb();
        var state = await ClientConnectionAuthority.ReadAsync(reader, key.AuthorizationId, new(),
            new() { PersonalKeysEnabledByDefault = installation }, DateTimeOffset.UtcNow, TestContext.Current.CancellationToken);
        Assert.Equal(enabled ? ClientConnectionDenial.None : ClientConnectionDenial.ApiKeysDisabled, state!.Denial);
    }

    [Fact]
    public async Task Disabling_denies_existing_keys_and_reenabling_restores_unexpired_authority()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var key = await ClientConnectionSeed.ConnectionAsync(fixture, fixture.Actor, kind: ClientConnectionKind.ApiKey);
        await using var db = fixture.TenantDb();
        var policy = new TenantClientPolicy { TenantId = fixture.Tenant, PersonalApiKeys = ApiKeyPolicySetting.Disabled };
        db.ClientPolicies.Add(policy);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        Assert.Equal(ClientConnectionDenial.ApiKeysDisabled, (await Read())!.Denial);
        policy.PersonalApiKeys = ApiKeyPolicySetting.Enabled; policy.Revision++;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        Assert.Equal(ClientConnectionDenial.None, (await Read())!.Denial);
        Task<ClientConnectionState?> Read() => ClientConnectionAuthority.ReadAsync(db, key.AuthorizationId, new(), new(),
            DateTimeOffset.UtcNow, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(ActorKind.User)]
    [InlineData(ActorKind.ServiceAccount)]
    public async Task Lowering_current_maximum_shortens_existing_keys(ActorKind kind)
    {
        await using var fixture = await IdentityFixture.CreateAsync(kind);
        var key = await ClientConnectionSeed.ConnectionAsync(fixture, fixture.Actor, kind: ClientConnectionKind.ApiKey);
        await using var db = fixture.TenantDb();
        var connection = await db.ClientConnections.SingleAsync(TestContext.Current.CancellationToken);
        var policy = new TenantClientPolicy { TenantId = fixture.Tenant,
            PersonalApiKeyMaxLifetimeSeconds = 60, ServiceApiKeyMaxLifetimeSeconds = 60 };
        db.ClientPolicies.Add(policy);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var current = await ClientConnectionAuthority.ReadAsync(db, key.AuthorizationId, new(), new(), connection.CreatedAt.AddSeconds(30), TestContext.Current.CancellationToken);
        Assert.Equal(connection.CreatedAt.AddSeconds(60), current!.ExpiresAt);
        Assert.Equal(ClientConnectionDenial.None, current.Denial);
        var expired = await ClientConnectionAuthority.ReadAsync(db, key.AuthorizationId, new(), new(), connection.CreatedAt.AddSeconds(60), TestContext.Current.CancellationToken);
        Assert.Equal(ClientConnectionDenial.Expired, expired!.Denial);
    }

    [Fact]
    public async Task Service_keys_ignore_personal_policy_and_interactive_evidence()
    {
        await using var fixture = await IdentityFixture.CreateAsync(ActorKind.ServiceAccount);
        var key = await ClientConnectionSeed.ConnectionAsync(fixture, fixture.Actor, kind: ClientConnectionKind.ApiKey);
        await using var db = fixture.TenantDb();
        db.ClientPolicies.Add(new() { TenantId = fixture.Tenant, PersonalApiKeys = ApiKeyPolicySetting.Disabled,
            PersonalApiKeyMaxLifetimeSeconds = 1, RequiredAuthenticationContextClass = "required", RequiredAuthenticationMethod = "mfa" });
        (await db.Memberships.SingleAsync(TestContext.Current.CancellationToken)).PersonalApiKeys = MemberApiKeyPolicy.Denied;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var state = await ClientConnectionAuthority.ReadAsync(db, key.AuthorizationId, new(),
            new() { PersonalKeysEnabledByDefault = false }, DateTimeOffset.UtcNow.AddDays(10), TestContext.Current.CancellationToken);
        Assert.Equal(ClientConnectionDenial.None, state!.Denial);
        Assert.Equal(["corfedo:repositories:code:read"], state.Capabilities);
    }
}
