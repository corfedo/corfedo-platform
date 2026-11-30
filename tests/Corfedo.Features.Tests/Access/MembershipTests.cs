using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Data.Entities.System;
using Corfedo.Identity.OAuth.Validation;
using Corfedo.Runtime.Audit;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using Corfedo.Testing.Application.Execution;

namespace Corfedo.Features.Tests.Access;

[Trait("Category", "Integration")]
public sealed class MembershipTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static ChangeMembershipRequest Suspend(IdentityFixture fixture, long revision = 1) => new()
    { ActorId = fixture.OtherActor, Role = AccessMemberRole.Member, State = AccessMemberState.Suspended, ExpectedAccessRevision = revision };

    [Fact]
    public async Task Suspension_revokes_every_credential_only_in_its_tenant_keeps_consents_and_activation_restores_none()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var world = await OAuthWorld.CreateAsync(fixture);
        using var signing = new ApiKeySigningKey();
        using var proof = new DpopKey();
        var first = await ApiKeyWorld.CreateAsync(world, "First", fixture.Tenant, signing, fixture.OtherActor, expiresAt: DateTimeOffset.UtcNow.AddDays(30));
        var second = await ApiKeyWorld.CreateAsync(world, "Second", fixture.Tenant, signing, fixture.OtherActor, expiresAt: DateTimeOffset.UtcNow.AddDays(30));
        await using (var db = fixture.SystemDb())
        {
            db.Memberships.Add(new() { TenantId = fixture.OtherTenant, ActorId = fixture.OtherActor });
            await db.SaveChangesAsync(Ct);
        }
        var foreign = await ApiKeyWorld.CreateAsync(world, "Other tenant", fixture.OtherTenant, signing, fixture.OtherActor, expiresAt: DateTimeOffset.UtcNow.AddDays(30));
        var interactive = await ClientConnectionSeed.ConnectionAsync(fixture, fixture.OtherActor);
        Guid session = Guid.NewGuid(), foreignSession = Guid.NewGuid();
        await using (var db = fixture.SystemDb())
        {
            db.ClientConsents.Add(new() { ConsentId = Guid.NewGuid(), TenantId = fixture.Tenant, ActorId = fixture.OtherActor, ClientId = ClientConnectionSeed.Client,
                Resource = ClientConnectionSeed.Resource, Capabilities = ["corfedo:repositories:code:read"], GrantedAt = DateTimeOffset.UtcNow });
            foreach (var (id, tenant, connection) in new[] { (session, fixture.Tenant, fixture.Connection), (foreignSession, fixture.OtherTenant, fixture.OtherTenantConnection) })
                db.AuthenticationSessions.Add(new() { SessionId = id, ActorId = fixture.OtherActor, ConnectionId = connection, TenantId = tenant, ActorSecurityRevision = 1,
                    IdentityRevision = 1, CredentialRevision = 1, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) });
            await db.SaveChangesAsync(Ct);
        }
        var issuer = await world.StartIssuerAsync();
        using var tokenClient = issuer.Client();
        var firstToken = await OAuthClient.AssertionAsync(tokenClient, first.ClientId, signing.Assertion(first.ClientId), proofKey: proof);
        var secondToken = await OAuthClient.AssertionAsync(tokenClient, second.ClientId, signing.Assertion(second.ClientId), proofKey: proof);
        // The other tenant's key obtains its tokens on that workspace's host.
        using var foreignTokenClient = issuer.Client(host: OAuthWorld.OtherIssuerUri.Host);
        var foreignToken = await OAuthClient.AssertionAsync(foreignTokenClient, foreign.ClientId,
            signing.Assertion(foreign.ClientId, audience: OAuthWorld.OtherIssuerUri.AbsoluteUri), proofKey: proof);
        Assert.True(firstToken.Succeeded, firstToken.Error); Assert.True(secondToken.Succeeded, secondToken.Error); Assert.True(foreignToken.Succeeded, foreignToken.Error);
        var api = await world.StartApiAsync();
        using var firstReader = proof.Client(api, firstToken.AccessToken!);
        using var secondReader = proof.Client(api, secondToken.AccessToken!);
        using var foreignReader = proof.Client(api, foreignToken.AccessToken!);
        Assert.Equal(HttpStatusCode.OK, (await firstReader.GetAsync("/api/v1/connection", Ct)).StatusCode);
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var gateway = transport.Local;
        var suspended = await gateway.InvokeAsync(Suspend(fixture), fixture.Authority, Ct);
        Assert.Equal(2, suspended.AccessRevision);
        foreach (var key in new[] { first, second })
        {
            Assert.NotNull((await OAuthClient.AssertionAsync(tokenClient, key.ClientId, signing.Assertion(key.ClientId), proofKey: proof)).Error);
            await AssertRevokedAsync(world, key);
        }
        await api.WaitForFeedAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await firstReader.GetAsync("/api/v1/connection", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await secondReader.GetAsync("/api/v1/connection", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await foreignReader.GetAsync("/api/v1/connection", Ct)).StatusCode);
        Assert.Equal("revoked", (await ClientConnectionSeed.StatusAsync(fixture, interactive.AuthorizationId)).Authorization);
        await using (var db = fixture.SystemDb())
        {
            Assert.Equal(MembershipState.Suspended, (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.OtherActor, Ct)).State);
            var revoked = await db.AuditEvents.IgnoreQueryFilters().Where(x => x.Action == AuditActions.ConnectionRevoked.Name && x.TenantId == fixture.Tenant).ToListAsync(Ct);
            Assert.Equal(new[] { first.ClientConnectionId, second.ClientConnectionId, interactive.ConnectionId }.Select(x => x.ToString("D")).Order(),
                revoked.Select(x => x.SubjectKey).Order());
            Assert.All(revoked, x => Assert.Equal(ConnectionRevocationCause.MembershipSuspended,
                JsonSerializer.Deserialize<ConnectionRevokedDetail>(x.Detail!, JsonSerializerOptions.Web)!.Cause));
            var sessions = await db.AuthenticationSessions.IgnoreQueryFilters().Where(x => x.ActorId == fixture.OtherActor).ToDictionaryAsync(x => x.SessionId, Ct);
            Assert.NotNull(sessions[session].RevokedAt);
            Assert.Null(sessions[foreignSession].RevokedAt);
            var revokedSession = await db.AuditEvents.IgnoreQueryFilters().SingleAsync(x => x.Action == AuditActions.SessionRevoked.Name, Ct);
            Assert.Equal((session.ToString("D"), SessionRevocationCause.MembershipSuspended),
                (revokedSession.SubjectKey, JsonSerializer.Deserialize<SessionRevokedDetail>(revokedSession.Detail!, JsonSerializerOptions.Web)!.Cause));
            // Suspension restricts; the member's consents stay.
            Assert.True(await db.ClientConsents.IgnoreQueryFilters().AnyAsync(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.OtherActor, Ct));
        }
        var activated = await gateway.InvokeAsync(Suspend(fixture, suspended.AccessRevision) with { State = AccessMemberState.Active }, fixture.Authority, Ct);
        Assert.Equal(3, activated.AccessRevision);
        foreach (var key in new[] { first, second })
        {
            await AssertRevokedAsync(world, key);
            Assert.NotNull((await OAuthClient.AssertionAsync(tokenClient, key.ClientId, signing.Assertion(key.ClientId), proofKey: proof)).Error);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await firstReader.GetAsync("/api/v1/connection", Ct)).StatusCode);
        Assert.Equal("revoked", (await ClientConnectionSeed.StatusAsync(fixture, interactive.AuthorizationId)).Authorization);
        Assert.Equal(HttpStatusCode.OK, (await foreignReader.GetAsync("/api/v1/connection", Ct)).StatusCode);
    }

    [Fact]
    public async Task Connections_issued_at_a_suspended_revision_stay_unusable_after_activation_and_new_ones_record_the_current_revision()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var world = await OAuthWorld.CreateAsync(fixture);
        using var signing = new ApiKeySigningKey();
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var suspended = await transport.Local.InvokeAsync(Suspend(fixture), fixture.Authority, Ct);
        // Issued at the suspension's revision, as an issuance racing it would be.
        var interactive = await ClientConnectionSeed.ConnectionAsync(fixture, fixture.OtherActor, credentialRevision: 2);
        var key = await ClientConnectionSeed.ConnectionAsync(fixture, fixture.OtherActor, kind: ClientConnectionKind.ApiKey, credentialRevision: 2);
        await transport.Local.InvokeAsync(Suspend(fixture, suspended.AccessRevision) with { State = AccessMemberState.Active }, fixture.Authority, Ct);
        var created = await ApiKeyWorld.CreateAsync(world, "After", fixture.Tenant, signing, fixture.OtherActor, expiresAt: DateTimeOffset.UtcNow.AddDays(30));
        await using var db = fixture.SystemDb();
        Assert.Equal(3, await db.Memberships.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.OtherActor)
            .Select(x => x.CredentialRevision).SingleAsync(Ct));
        foreach (var authorization in new[] { interactive.AuthorizationId, key.AuthorizationId })
            Assert.Equal(ClientConnectionDenial.MembershipUnavailable, (await ClientConnectionAuthority.ReadAsync(db, authorization, new(), new(),
                DateTimeOffset.UtcNow, Ct))!.Denial);
        var connection = await db.ClientConnections.IgnoreQueryFilters().SingleAsync(x => x.ClientConnectionId == created.ClientConnectionId, Ct);
        Assert.Equal(3, connection.CredentialRevision);
        Assert.True((await ClientConnectionAuthority.EvaluateAsync(db, connection, new(), new(), DateTimeOffset.UtcNow, Ct)).IsCurrent);
    }

    [Fact]
    public async Task The_administrator_safeguard_counts_only_identities_an_authentication_proved()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using (var db = fixture.SystemDb())
        {
            (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.OtherActor, Ct)).Role =
                MembershipRole.Administrator;
            // The caller's identity was created without an authentication, as provisioning creates one; the other administrator's was proven.
            db.ExternalIdentities.AddRange(new ExternalIdentity { ActorId = fixture.Actor, Issuer = IdentityFixture.Issuer, Subject = "admin" },
                new ExternalIdentity { ActorId = fixture.OtherActor, Issuer = IdentityFixture.Issuer, Subject = "other", VerifiedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var suspend = Suspend(fixture) with { Role = AccessMemberRole.Administrator };
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await transport.Local.InvokeAsync(suspend, fixture.Authority, Ct))).Code);
        await using (var db = fixture.SystemDb())
        {
            (await db.ExternalIdentities.SingleAsync(x => x.Subject == "admin", Ct)).VerifiedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(Ct);
        }
        Assert.Equal(AccessMemberState.Suspended, (await transport.Local.InvokeAsync(suspend, fixture.Authority, Ct)).State);
    }

    [Fact]
    public async Task Removing_a_suspended_member_keeps_them_out_until_an_administrator_allows_rejoining()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var suspended = await transport.Local.InvokeAsync(Suspend(fixture), fixture.Authority, Ct);
        var removed = await transport.Local.InvokeAsync(new RemoveMemberRequest { ActorId = fixture.OtherActor, ExpectedAccessRevision = suspended.AccessRevision },
            fixture.Authority, Ct);
        await using (var db = fixture.SystemDb())
            Assert.Equal(MembershipState.Suspended, (await db.Memberships.IgnoreQueryFilters()
                .SingleAsync(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.OtherActor, Ct)).State);
        var listed = await transport.Local.InvokeAsync(new ListMembersRequest { Removed = true }, fixture.Authority, Ct);
        Assert.Equal([fixture.OtherActor], listed.Members.Select(x => x.ActorId));
        Assert.NotNull(listed.Members[0].RemovedAt);
        Assert.DoesNotContain(fixture.OtherActor, (await transport.Local.InvokeAsync(new ListMembersRequest(), fixture.Authority, Ct)).Members.Select(x => x.ActorId));
        // Only a removed, suspended member can be allowed to rejoin, at the current revision.
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(async () => await transport.Local.InvokeAsync(
            new AllowMemberRejoinRequest { ActorId = fixture.Actor, ExpectedAccessRevision = removed.AccessRevision }, fixture.Authority, Ct))).Code);
        Assert.Equal(FailureCode.RevisionChanged, (await Assert.ThrowsAsync<OperationFailure>(async () => await transport.Local.InvokeAsync(
            new AllowMemberRejoinRequest { ActorId = fixture.OtherActor, ExpectedAccessRevision = suspended.AccessRevision }, fixture.Authority, Ct))).Code);
        var allowed = await transport.Local.InvokeAsync(new AllowMemberRejoinRequest { ActorId = fixture.OtherActor, ExpectedAccessRevision = removed.AccessRevision },
            fixture.Authority, Ct);
        Assert.Equal(removed.AccessRevision + 1, allowed.AccessRevision);
        await using var check = fixture.SystemDb();
        var member = await check.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.OtherActor, Ct);
        Assert.Equal((MembershipState.Active, true), (member.State, member.RemovedAt is not null));
        var audit = await check.AuditEvents.IgnoreQueryFilters().Where(x => x.Action == AuditActions.MembershipChanged.Name).OrderBy(x => x.CreatedAt).ToListAsync(Ct);
        Assert.Equal(new AuditChange<string> { From = "suspended", To = "active" },
            JsonSerializer.Deserialize<MembershipChangedDetail>(audit[^1].Detail!, JsonSerializerOptions.Web)!.State);
        Assert.Empty((await transport.Local.InvokeAsync(new ListMembersRequest { Removed = true }, fixture.Authority, Ct)).Members);
    }

    [Fact]
    public async Task Removal_ends_access_credentials_and_personal_contexts_in_the_workspace_and_keeps_search_history()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var world = await OAuthWorld.CreateAsync(fixture);
        using var signing = new ApiKeySigningKey();
        var key = await ApiKeyWorld.CreateAsync(world, "Removed", fixture.Tenant, signing, fixture.OtherActor, expiresAt: DateTimeOffset.UtcNow.AddDays(30));
        var interactive = await ClientConnectionSeed.ConnectionAsync(fixture, fixture.OtherActor);
        var repository = await CatalogTestData.AddRepositoryAsync(fixture);
        Guid session = Guid.NewGuid(), foreignSession = Guid.NewGuid(), personal = Guid.NewGuid(), workspace = Guid.NewGuid();
        await using (var db = fixture.SystemDb())
        {
            db.Memberships.Add(new() { TenantId = fixture.OtherTenant, ActorId = fixture.OtherActor });
            await db.SaveChangesAsync(Ct);
            db.GroupMembers.Add(new() { TenantId = fixture.Tenant, GroupId = fixture.Group, ActorId = fixture.OtherActor });
            db.ActorGrants.Add(new() { TenantId = fixture.Tenant, ActorId = fixture.OtherActor, Role = TenantRole.AccessManager });
            db.RepositoryActorGrants.Add(new() { TenantId = fixture.Tenant, RepositoryId = repository, ActorId = fixture.OtherActor, Role = RepositoryRole.Reader });
            foreach (var tenant in new[] { fixture.Tenant, fixture.OtherTenant })
                db.ClientConsents.Add(new() { ConsentId = Guid.NewGuid(), TenantId = tenant, ActorId = fixture.OtherActor, ClientId = ClientConnectionSeed.Client,
                    Resource = ClientConnectionSeed.Resource, Capabilities = ["corfedo:repositories:code:read"], GrantedAt = DateTimeOffset.UtcNow });
            foreach (var (id, tenant, connection) in new[] { (session, fixture.Tenant, fixture.Connection), (foreignSession, fixture.OtherTenant, fixture.OtherTenantConnection) })
                db.AuthenticationSessions.Add(new() { SessionId = id, ActorId = fixture.OtherActor, ConnectionId = connection, TenantId = tenant, ActorSecurityRevision = 1,
                    IdentityRevision = 1, CredentialRevision = 1, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) });
            db.SearchHistoryEntries.Add(new() { EntryId = Guid.NewGuid(), TenantId = fixture.Tenant, ActorId = fixture.OtherActor, Query = "removal",
                LastSubmittedAt = DateTimeOffset.UtcNow, CanonicalHash = new byte[32] });
            db.SavedRepositoryContexts.AddRange(new() { TenantId = fixture.Tenant, ContextId = personal, ActorId = fixture.OtherActor, Name = "Mine" },
                new() { TenantId = fixture.Tenant, ContextId = workspace, Name = "Shared" });
            await db.SaveChangesAsync(Ct);
            db.SavedContextRepositories.AddRange(new() { TenantId = fixture.Tenant, ContextId = personal, RepositoryId = repository },
                new() { TenantId = fixture.Tenant, ContextId = workspace, RepositoryId = repository });
            await db.SaveChangesAsync(Ct);
        }
        var foreign = await ClientConnectionSeed.ConnectionAsync(fixture, fixture.OtherActor, fixture.OtherTenant);
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var removed = await transport.Local.InvokeAsync(new RemoveMemberRequest { ActorId = fixture.OtherActor, ExpectedAccessRevision = 1 }, fixture.Authority, Ct);
        Assert.Equal(2, removed.AccessRevision);

        await AssertRevokedAsync(world, key);
        Assert.Equal("revoked", (await ClientConnectionSeed.StatusAsync(fixture, interactive.AuthorizationId)).Authorization);
        Assert.Equal("valid", (await ClientConnectionSeed.StatusAsync(fixture, foreign.AuthorizationId)).Authorization);
        await using var check = fixture.SystemDb();
        // The membership row stays, marked removed; the soft-deletion filter hides it. The member's search history stays too.
        Assert.NotNull((await check.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.OtherActor, Ct)).RemovedAt);
        Assert.False(await check.Memberships.IgnoreQueryFilters([CorfedoQueryFilters.TenantIsolation])
            .AnyAsync(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.OtherActor, Ct));
        Assert.True(await check.Memberships.IgnoreQueryFilters().AnyAsync(x => x.TenantId == fixture.OtherTenant && x.ActorId == fixture.OtherActor, Ct));
        Assert.False(await check.GroupMembers.IgnoreQueryFilters().AnyAsync(x => x.ActorId == fixture.OtherActor, Ct));
        Assert.False(await check.ActorGrants.IgnoreQueryFilters().AnyAsync(x => x.ActorId == fixture.OtherActor, Ct));
        Assert.False(await check.RepositoryActorGrants.IgnoreQueryFilters().AnyAsync(x => x.ActorId == fixture.OtherActor, Ct));
        Assert.Equal([fixture.OtherTenant], await check.ClientConsents.IgnoreQueryFilters().Where(x => x.ActorId == fixture.OtherActor).Select(x => x.TenantId).ToListAsync(Ct));
        var sessions = await check.AuthenticationSessions.IgnoreQueryFilters().Where(x => x.ActorId == fixture.OtherActor).ToDictionaryAsync(x => x.SessionId, Ct);
        Assert.NotNull(sessions[session].RevokedAt);
        Assert.Null(sessions[foreignSession].RevokedAt);
        Assert.True(await check.ChangeFeed.AnyAsync(x => x.Kind == ChangeKind.SessionSecurity && x.Key == session.ToString("D"), Ct));
        Assert.True(await check.SearchHistoryEntries.IgnoreQueryFilters().AnyAsync(x => x.ActorId == fixture.OtherActor, Ct));
        // The member's personal contexts go with the membership; workspace contexts stay.
        Assert.Equal([workspace], await check.SavedRepositoryContexts.IgnoreQueryFilters().Select(x => x.ContextId).ToListAsync(Ct));
        Assert.Equal([workspace], await check.SavedContextRepositories.IgnoreQueryFilters().Select(x => x.ContextId).ToListAsync(Ct));
        // One change set holds the removal with its counts and a row for each revoked connection and session, all by the administrator.
        var removal = await check.AuditEvents.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.Action == AuditActions.MembershipRemoved.Name, Ct);
        Assert.Equal(new MembershipRemovedDetail { Groups = 1, TenantRoles = 1, RepositoryGrants = 1, ApiKeys = 1, InteractiveConnections = 1, Sessions = 1 },
            JsonSerializer.Deserialize<MembershipRemovedDetail>(removal.Detail!, JsonSerializerOptions.Web));
        var changeSet = await check.AuditEvents.IgnoreQueryFilters().Where(x => x.ChangeSetId == removal.ChangeSetId).ToListAsync(Ct);
        Assert.All(changeSet, x => Assert.Equal((fixture.Tenant, fixture.Actor, AuditSourceKind.Invocation), (x.TenantId, x.ActorId, x.Source)));
        var revokedSession = changeSet.Single(x => x.Action == AuditActions.SessionRevoked.Name);
        Assert.Equal((session.ToString("D"), SessionRevocationCause.MemberRemoved),
            (revokedSession.SubjectKey, JsonSerializer.Deserialize<SessionRevokedDetail>(revokedSession.Detail!, JsonSerializerOptions.Web)!.Cause));
        var revokedConnections = changeSet.Where(x => x.Action == AuditActions.ConnectionRevoked.Name).ToList();
        Assert.Equal(new[] { key.ClientConnectionId, interactive.ConnectionId }.Select(x => x.ToString("D")).Order(), revokedConnections.Select(x => x.SubjectKey).Order());
        Assert.All(revokedConnections, x => Assert.Equal(ConnectionRevocationCause.MemberRemoved,
            JsonSerializer.Deserialize<ConnectionRevokedDetail>(x.Detail!, JsonSerializerOptions.Web)!.Cause));
        Assert.Equal(4, changeSet.Count);
        Assert.Single(await check.ChangeFeed.Where(x => x.Kind == ChangeKind.MemberAccess && x.TenantId == fixture.Tenant && x.Revision == 2).ToListAsync(Ct));
    }

    [Fact]
    public async Task Failure_after_the_membership_save_rolls_back_framework_revocations_audit_and_feed()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var world = await OAuthWorld.CreateAsync(fixture);
        using var signing = new ApiKeySigningKey();
        var keys = new[]
        {
            await ApiKeyWorld.CreateAsync(world, "First", fixture.Tenant, signing, fixture.OtherActor, expiresAt: DateTimeOffset.UtcNow.AddDays(30)),
            await ApiKeyWorld.CreateAsync(world, "Second", fixture.Tenant, signing, fixture.OtherActor, expiresAt: DateTimeOffset.UtcNow.AddDays(30))
        };
        var failure = new FailMembershipCommit();
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register, interceptor: failure);
        await InvocationFailures.InternalAsync<MembershipCommitFailure>(async () => await transport.Local.InvokeAsync(Suspend(fixture), fixture.Authority, Ct));
        Assert.True(failure.Fired);
        await using var db = fixture.SystemDb();
        Assert.Equal(MembershipState.Active, (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.OtherActor, Ct)).State);
        Assert.Equal(1, (await db.TenantAccessStates.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant, Ct)).Revision);
        Assert.Empty(await db.AuditEvents.IgnoreQueryFilters().Where(x => x.Action == AuditActions.ConnectionRevoked.Name || x.Action == "membership.changed").ToArrayAsync(Ct));
        Assert.Empty(await db.ChangeFeed.Where(x => x.Kind == ChangeKind.TenantAccess || x.Kind == ChangeKind.ClientConnection && x.Revision > 1).ToArrayAsync(Ct));
        foreach (var key in keys)
        {
            var connection = await db.ClientConnectionsInScope().SingleAsync(x => x.ClientConnectionId == key.ClientConnectionId, Ct);
            Assert.True(await db.ValidAuthorizationIds().ContainsAsync(connection.AuthorizationId, Ct));
            Assert.Equal(1, connection.Revision);
            var application = await db.Set<OpenIddictEntityFrameworkCoreApplication<Guid>>().SingleAsync(x => x.ClientId == key.ClientId, Ct);
            Assert.Contains("ept:token", application.Permissions);
            Assert.Contains("gt:client_credentials", application.Permissions);
        }
    }

    [Fact]
    public async Task A_directly_disabled_actor_is_denied_at_issuance_and_by_the_gateway_without_revocation()
    {
        await using var world = await OAuthWorld.CreateAsync();
        using var signing = new ApiKeySigningKey();
        using var proof = new DpopKey();
        var key = await ApiKeyWorld.CreateAsync(world, "Disabled actor", world.Identity.Tenant, signing);
        var issuer = await world.StartIssuerAsync();
        using var tokenClient = issuer.Client();
        var token = await OAuthClient.AssertionAsync(tokenClient, key.ClientId, signing.Assertion(key.ClientId), proofKey: proof);
        Assert.True(token.Succeeded, token.Error);
        var api = await world.StartApiAsync(map: app => app.MapGroup("/api/test").WithMetadata(new ChannelAdmission { Channel = InvocationChannel.Api })
            .MapGet("/authority", (HttpContext http) => http.Features.Get<InvocationAuthority>()!));
        using var reader = proof.Client(api, token.AccessToken!);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/v1/connection", Ct)).StatusCode);
        await using (var db = world.Identity.SystemDb())
        {
            (await db.Actors.SingleAsync(x => x.ActorId == key.ActorId, Ct)).State = ActorState.Disabled;
            await db.SaveChangesAsync(Ct);
            var connection = await db.ClientConnectionsInScope().SingleAsync(x => x.ClientConnectionId == key.ClientConnectionId, Ct);
            var state = await ClientConnectionAuthority.EvaluateAsync(db, connection, world.Settings().OAuth.Human, world.Settings().ApiKeys, DateTimeOffset.UtcNow, Ct);
            Assert.Equal(ClientConnectionDenial.ActorUnavailable, state.Denial);
            Assert.True(await db.ValidAuthorizationIds().ContainsAsync(connection.AuthorizationId, Ct));
        }
        Assert.NotNull((await OAuthClient.AssertionAsync(tokenClient, key.ClientId, signing.Assertion(key.ClientId), proofKey: proof)).Error);
        // Channel admission does not evaluate actor state; the Gateway does for every product operation.
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/v1/connection", Ct)).StatusCode);
        var caller = (await reader.GetFromJsonAsync<InvocationAuthority>("/api/test/authority", Ct))!;
        await using var transport = await AccessTransport.StartAsync(world.Identity, TestOperations.Register, channel: InvocationChannel.Api);
        var lookup = new Corfedo.Contracts.Search.LookupScopeNamesRequest { Prefix = "", Target = Corfedo.Contracts.Search.ScopeNameTarget.Repositories };
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() =>
            transport.LocalCatalog.InvokeAsync(lookup, caller, Ct).AsTask())).Code);
    }

    [Fact]
    public async Task Service_account_keys_are_independent_of_the_admin_creator_membership()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var world = await OAuthWorld.CreateAsync(fixture);
        using var signing = new ApiKeySigningKey();
        using var proof = new DpopKey();
        var actor = Guid.NewGuid();
        await using (var db = fixture.SystemDb())
        {
            db.AddRange(new Actor { ActorId = actor, Kind = ActorKind.ServiceAccount },
                new TenantMembership { TenantId = fixture.Tenant, ActorId = actor },
                new ServiceAccount { TenantId = fixture.Tenant, ActorId = actor, Name = "Independent", CreatedByActorId = fixture.Actor, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        var key = await ApiKeyWorld.CreateAsync(world, "Independent", fixture.Tenant, signing, actor);
        var issuer = await world.StartIssuerAsync();
        using var tokenClient = issuer.Client();
        var token = await OAuthClient.AssertionAsync(tokenClient, key.ClientId, signing.Assertion(key.ClientId), proofKey: proof);
        Assert.True(token.Succeeded, token.Error);
        await using (var db = fixture.SystemDb())
        {
            db.GroupMembers.RemoveRange(await db.GroupMembers.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.Actor).ToArrayAsync(Ct));
            db.Memberships.Remove(await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.Actor, Ct));
            await db.SaveChangesAsync(Ct);
        }
        var api = await world.StartApiAsync();
        using var reader = proof.Client(api, token.AccessToken!);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/v1/connection", Ct)).StatusCode);
        Assert.True((await OAuthClient.AssertionAsync(tokenClient, key.ClientId, signing.Assertion(key.ClientId), proofKey: proof)).Succeeded);
    }

    private static Task AssertRevokedAsync(OAuthWorld world, ApiKeyCreated key) => world.OperatorServicesAsync(async services =>
    {
        var db = services.GetRequiredService<CorfedoDbContext>();
        var connection = await db.ClientConnectionsInScope().SingleAsync(x => x.ClientConnectionId == key.ClientConnectionId, Ct);
        Assert.False(await db.ValidAuthorizationIds().ContainsAsync(connection.AuthorizationId, Ct));
        Assert.All(await db.Set<OpenIddictEntityFrameworkCoreToken<Guid>>().Where(x => x.Authorization!.Id == connection.AuthorizationId).Select(x => x.Status).ToArrayAsync(Ct), status => Assert.Equal("revoked", status));
        var manager = services.GetRequiredService<IOpenIddictApplicationManager>();
        var app = (await manager.FindByClientIdAsync(key.ClientId, Ct))!;
        var permissions = await manager.GetPermissionsAsync(app, Ct);
        Assert.DoesNotContain(permissions, x => x.StartsWith("ept:", StringComparison.Ordinal) || x.StartsWith("gt:", StringComparison.Ordinal));
        Assert.Single((await manager.GetJsonWebKeySetAsync(app, Ct))!.Keys);
        return 0;
    });

    private sealed class MembershipCommitFailure : Exception;
    private sealed class FailMembershipCommit : SaveChangesInterceptor
    {
        public bool Fired { get; private set; }
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<AuditEvent>().Any(x => x.Entity.Action == "membership.changed"))
            { Fired = true; throw new MembershipCommitFailure(); }
            return ValueTask.FromResult(result);
        }
    }
}
