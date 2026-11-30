using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ChangeKind = Corfedo.Data.Entities.System.ChangeKind;

namespace Corfedo.Features.Tests.Access.Setup;

/// <summary>Installation setup through the setup operations, invoked as the installation's system actor with a setup session.</summary>
[Trait("Category", "Integration")]
public sealed class SetupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly SignInConfigurationInput Okta = new()
    {
        Issuer = "https://okta.example.test", ClientId = "corfedo", Template = AccessSignInTemplate.Okta, SubjectMapping = AccessSubjectMapping.Subject
    };

    [Fact]
    public async Task Setup_creates_one_workspace_and_confirms_only_its_own_tested_identity_once()
    {
        await using var fixture = await UnsetAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var first = await SetupSessionAsync(fixture);
        Assert.Null((await gateway.InvokeAsync(new GetSetupStatusRequest(), first, Ct)).Workspace);
        // Connections need the workspace.
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(Create(), first, Ct));
        var workspace = (await gateway.InvokeAsync(new CreateSetupWorkspaceRequest { Name = "Acme", Slug = "acme" }, first, Ct)).Workspace;
        Assert.Equal(first.Authority.TenantId, workspace.TenantId);

        // A later session continues in the stored workspace and cannot create another; its reserved workspace is not the setup workspace.
        var second = await SetupSessionAsync(fixture);
        await AssertFailsAsync(FailureCode.Unauthenticated, () => gateway.InvokeAsync(new GetSetupStatusRequest(), second, Ct));
        second = second with { Authority = second.Authority with { TenantId = workspace.TenantId } };
        Assert.Equal("acme", (await gateway.InvokeAsync(new GetSetupStatusRequest(), second, Ct)).Workspace!.Slug);
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(new CreateSetupWorkspaceRequest { Name = "Other", Slug = "other" }, second, Ct));

        var connection = (await gateway.InvokeAsync(Create(), first, Ct)).ConnectionId;
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(new CompleteSetupRequest { ConnectionId = connection }, first, Ct));
        var candidate = (await gateway.InvokeAsync(new StartSetupTestRequest { ConnectionId = connection }, first, Ct)).CandidateRevision;
        // Another session's test is not evidence for this one.
        await gateway.InvokeAsync(Record(connection, candidate, "other-subject"), AccessTransport.IssuerCompletion(second.Authority), Ct);
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(new CompleteSetupRequest { ConnectionId = connection }, first, Ct));
        // An identity the conditions do not admit cannot be confirmed.
        await gateway.InvokeAsync(Record(connection, candidate, "admin-subject") with { Admitted = false }, AccessTransport.IssuerCompletion(first.Authority), Ct);
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(new CompleteSetupRequest { ConnectionId = connection }, first, Ct));
        await gateway.InvokeAsync(Record(connection, candidate, "admin-subject"), AccessTransport.IssuerCompletion(first.Authority), Ct);
        var status = await gateway.InvokeAsync(new GetSetupStatusRequest(), first, Ct);
        Assert.Equal(("admin-subject", candidate, true), (status.Test!.Subject, status.Test.Revision, status.Test.Admitted));

        var completed = await gateway.InvokeAsync(new CompleteSetupRequest { ConnectionId = connection }, first, Ct);
        Assert.Equal(workspace, completed.Workspace);
        // Setup authority ends with completion, for every session.
        await AssertFailsAsync(FailureCode.Unauthenticated, () => gateway.InvokeAsync(new CompleteSetupRequest { ConnectionId = connection }, first, Ct));
        await AssertFailsAsync(FailureCode.Unauthenticated, () => gateway.InvokeAsync(new GetSetupStatusRequest(), second, Ct));

        await using var db = fixture.SystemDb();
        var installation = await db.Installations.IgnoreQueryFilters().SingleAsync(Ct);
        Assert.Equal((false, workspace.TenantId), (installation.SingleTenant, installation.DefaultTenantId));
        Assert.NotNull(installation.SetupCompletedAt);
        var identity = await db.ExternalIdentities.IgnoreQueryFilters().SingleAsync(x => x.Subject == "admin-subject", Ct);
        Assert.Equal((completed.ActorId, "https://okta.example.test"), (identity.ActorId, identity.Issuer));
        var member = await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == workspace.TenantId, Ct);
        Assert.Equal((completed.ActorId, MembershipRole.Administrator, MembershipState.Active), (member.ActorId, member.Role, member.State));
        var row = await db.SignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == connection, Ct);
        Assert.Equal((SignInConnectionState.Enabled, candidate, (long?)null), (row.State, row.WorkingRevision, row.CandidateRevision));
        Assert.True((await db.TenantSignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == connection, Ct)).Preferred);
        Assert.NotNull((await db.SetupSessions.SingleAsync(x => x.SessionId == first.Authority.Provenance.CredentialReference, Ct)).EndedAt);
        // Setup's rows are the setup authority's, through the first session; the confirmed identity is an installation row.
        var audits = await db.AuditEvents.IgnoreQueryFilters().Where(x => x.TenantId == workspace.TenantId).ToListAsync(Ct);
        Assert.Equal(["installation.setup_completed", "installation.workspace_created", "sign_in.connection.activated", "sign_in.connection.created",
            "sign_in.connection.tested", "sign_in.connection.tested", "sign_in.connection.tested", "tenant.sign_in.allowed_changed"], audits.Select(x => x.Action).Order());
        var identityCreated = await db.AuditEvents.SingleAsync(x => x.Action == AuditActions.IdentityCreated.Name && x.SubjectKey == completed.ActorId.ToString("D"), Ct);
        Assert.Null(identityCreated.TenantId);
        Assert.All(audits.Where(x => x.Action != "sign_in.connection.tested").Append(identityCreated), x => Assert.Equal(
            (fixture.SystemActor, AuditSourceKind.Invocation, AuditChannel.Browser, AuditCredentialKind.Session, first.Authority.Provenance.CredentialReference),
            (x.ActorId, x.Source, x.Channel, x.CredentialKind, x.CredentialReference)));
        Assert.True(await db.ChangeFeed.AnyAsync(x => x.Kind == ChangeKind.MemberAccess && x.TenantId == workspace.TenantId, Ct));
        Assert.True(await db.ChangeFeed.AnyAsync(x => x.Kind == ChangeKind.TenantHost && x.TenantId == workspace.TenantId, Ct));
    }

    [Fact]
    public async Task An_expired_session_is_refused_and_concurrent_completions_appoint_one_administrator()
    {
        await using var fixture = await UnsetAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var expired = await SetupSessionAsync(fixture, DateTimeOffset.UtcNow.AddSeconds(-1));
        await AssertFailsAsync(FailureCode.Unauthenticated, () => gateway.InvokeAsync(new GetSetupStatusRequest(), expired, Ct));

        var first = await SetupSessionAsync(fixture);
        var tenant = (await gateway.InvokeAsync(new CreateSetupWorkspaceRequest { Name = "Acme", Slug = "acme" }, first, Ct)).Workspace.TenantId;
        var second = await SetupSessionAsync(fixture, tenant: tenant);
        var connection = (await gateway.InvokeAsync(Create(), first, Ct)).ConnectionId;
        await gateway.InvokeAsync(Record(connection, 1, "first"), AccessTransport.IssuerCompletion(first.Authority), Ct);
        await gateway.InvokeAsync(Record(connection, 1, "second"), AccessTransport.IssuerCompletion(second.Authority), Ct);
        var results = await Task.WhenAll(new[] { first, second }.Select(async session =>
        {
            try { return (await gateway.InvokeAsync(new CompleteSetupRequest { ConnectionId = connection }, session, Ct)).ActorId; }
            catch (OperationFailure failure) when (failure.Code == FailureCode.Unauthenticated) { return (Guid?)null; }
        }));
        var appointed = Assert.Single(results, x => x is not null);
        await using var db = fixture.SystemDb();
        Assert.Equal(appointed, (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == tenant, Ct)).ActorId);
    }

    private static CreateSetupConnectionRequest Create() => new() { Name = "Okta", Configuration = Okta, ClientSecret = "okta-secret" };

    private static RecordSetupTestRequest Record(Guid connection, long revision, string subject) =>
        new() { ConnectionId = connection, Revision = revision, Verification = false, Subject = subject, Email = subject + "@example.test", Admitted = true };

    /// <summary>The fixture installation before setup: no hosting mode, workspace or completion; the fixture's own tenants stay.</summary>
    private static async Task<IdentityFixture> UnsetAsync()
    {
        var fixture = await IdentityFixture.CreateAsync();
        await UnsetAsync(fixture);
        return fixture;
    }

    internal static async Task UnsetAsync(IdentityFixture fixture)
    {
        await using var db = fixture.SystemDb();
        var installation = await db.Installations.IgnoreQueryFilters().SingleAsync(Ct);
        (installation.SingleTenant, installation.DefaultTenantId, installation.SetupCompletedAt) = (null, null, null);
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>Adds a setup session, which reserves a new workspace unless <paramref name="tenant"/> names the stored one, and its setup authority.</summary>
    internal static async Task<TrustedInvocation> SetupSessionAsync(IdentityFixture fixture, DateTimeOffset? expires = null, Guid? tenant = null,
        SetupPurpose purpose = SetupPurpose.Setup)
    {
        var ends = expires ?? DateTimeOffset.UtcNow.AddMinutes(30);
        var session = new SetupSession
        {
            SessionId = Guid.NewGuid(), Purpose = purpose, WorkspaceId = tenant ?? Guid.NewGuid(), TokenHash = new byte[32], CreatedAt = ends.AddMinutes(-30),
            ExpiresAt = ends
        };
        await using (var db = fixture.SystemDb())
        {
            db.SetupSessions.Add(session);
            await db.SaveChangesAsync(Ct);
        }
        return new(AccessTransport.TestSender(), new InvocationAuthority
        {
            ActorId = fixture.SystemActor, TenantId = session.WorkspaceId, Permissions = Corfedo.Contracts.Authorization.DelegatedPermissions.None,
            Selection = Corfedo.Contracts.Authorization.ResourceSelection.All, ValidUntil = DateTimeOffset.UtcNow.AddSeconds(30), ContinuityId = session.SessionId,
            Provenance = new() { Channel = InvocationChannel.Browser, Origin = InvocationChannel.Browser, CredentialReference = session.SessionId, CorrelationId = Guid.NewGuid() }
        });
    }

    internal static async Task AssertFailsAsync<T>(FailureCode code, Func<ValueTask<T>> call) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<OperationFailure>(() => call().AsTask())).Code);

    internal static async Task<IHost> StartAsync(IdentityFixture fixture)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway);
        await host.StartAsync(Ct);
        return host;
    }
}
