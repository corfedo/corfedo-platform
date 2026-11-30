using System.Text.Json;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Corfedo.Features.Tests.Access.Setup.SetupTests;

namespace Corfedo.Features.Tests.Access.Setup;

/// <summary>Recovery of a set-up workspace through the setup operations with a recovery session.</summary>
[Trait("Category", "Integration")]
public sealed class RecoveryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Repair_skips_the_lockout_refusal_and_appoints_nobody()
    {
        // The administrator has no identity under an allowed connection, so Settings › Sign-in refuses to disable the only connection.
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var summary = (await gateway.InvokeAsync(new ListSignInConnectionsRequest(), Admin(fixture), Ct)).Connections.Single(x => x.ConnectionId == fixture.Connection);
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(new DisableSignInConnectionRequest
            { ConnectionId = fixture.Connection, ExpectedRevision = summary.Revision }, Admin(fixture), Ct));
        var recovery = await SetupSessionAsync(fixture, tenant: fixture.Tenant, purpose: SetupPurpose.Recovery);
        // Recovery never completes setup, and setup authority never satisfies Settings › Sign-in.
        await AssertFailsAsync(FailureCode.Unauthenticated, () => gateway.InvokeAsync(new CompleteSetupRequest { ConnectionId = fixture.Connection }, recovery, Ct));
        await AssertFailsAsync(FailureCode.PermissionDenied, () => gateway.InvokeAsync(new ListSignInConnectionsRequest(), recovery, Ct));

        var disabled = await gateway.InvokeAsync(new DisableSetupConnectionRequest { ConnectionId = fixture.Connection, ExpectedRevision = summary.Revision }, recovery, Ct);
        Assert.Equal(AccessSignInState.Disabled, disabled.State);
        // Revision checks still apply.
        await AssertFailsAsync(FailureCode.RevisionChanged, () => gateway.InvokeAsync(new DisableSetupConnectionRequest
            { ConnectionId = fixture.Connection, ExpectedRevision = summary.Revision }, recovery, Ct));
        await gateway.InvokeAsync(new EndRecoveryRequest(), recovery, Ct);
        await AssertFailsAsync(FailureCode.Unauthenticated, () => gateway.InvokeAsync(new GetSetupStatusRequest(), recovery, Ct));

        await using var db = fixture.SystemDb();
        Assert.Equal([(fixture.Actor, MembershipRole.Administrator), (fixture.OtherActor, MembershipRole.Member)],
            (await db.Memberships.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant).OrderBy(x => x.Role == MembershipRole.Member)
                .Select(x => new { x.ActorId, x.Role }).ToListAsync(Ct)).Select(x => (x.ActorId, x.Role)));
        Assert.Contains("recovery.ended", await db.AuditEvents.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant).Select(x => x.Action).ToListAsync(Ct));
    }

    [Fact]
    public async Task Appointment_verifies_through_the_working_revision_while_a_candidate_is_pending_and_restores_a_removed_member()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using (var db = fixture.SystemDb())
        {
            // The other member was removed and later signs in again through the working revision.
            db.ExternalIdentities.Add(new() { ActorId = fixture.OtherActor, Issuer = IdentityFixture.Issuer, Subject = "other", VerifiedAt = DateTimeOffset.UtcNow });
            (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.OtherActor, Ct)).RemovedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var recovery = await SetupSessionAsync(fixture, tenant: fixture.Tenant, purpose: SetupPurpose.Recovery);
        var status = await gateway.InvokeAsync(new GetSetupStatusRequest(), recovery, Ct);
        var connection = status.Connections.Single(x => x.Connection.ConnectionId == fixture.Connection);
        // A pending candidate on another issuer does not change which revision verifies.
        await gateway.InvokeAsync(new ChangeSetupConnectionRequest
        {
            ConnectionId = fixture.Connection, ExpectedRevision = connection.Connection.Revision, Name = "Changed",
            Configuration = new() { Issuer = "https://changed.example.test", ClientId = "web", Template = AccessSignInTemplate.Generic, SubjectMapping = AccessSubjectMapping.Subject }
        }, recovery, Ct);
        var working = (await gateway.InvokeAsync(new StartSetupVerificationRequest { ConnectionId = fixture.Connection }, recovery, Ct)).WorkingRevision;
        Assert.Equal(1, working);
        // Without a verification of this session, nobody is appointed.
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(new AppointAdministratorRequest { ConnectionId = fixture.Connection }, recovery, Ct));
        // The candidate's test is not a verification.
        await gateway.InvokeAsync(new RecordSetupTestRequest { ConnectionId = fixture.Connection, Revision = 2, Verification = false, Subject = "other", Admitted = true },
            AccessTransport.IssuerCompletion(recovery.Authority), Ct);
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(new AppointAdministratorRequest { ConnectionId = fixture.Connection }, recovery, Ct));
        await gateway.InvokeAsync(new RecordSetupTestRequest { ConnectionId = fixture.Connection, Revision = working, Verification = true, Subject = "other",
            Admitted = true }, AccessTransport.IssuerCompletion(recovery.Authority), Ct);

        var appointed = await gateway.InvokeAsync(new AppointAdministratorRequest { ConnectionId = fixture.Connection }, recovery, Ct);
        Assert.Equal((fixture.OtherActor, AccessAppointment.Restored), (appointed.ActorId, appointed.Appointment));
        await AssertFailsAsync(FailureCode.Unauthenticated, () => gateway.InvokeAsync(new AppointAdministratorRequest { ConnectionId = fixture.Connection }, recovery, Ct));

        // A new identity becomes a new administrator; a disabled account cannot be appointed.
        var next = await SetupSessionAsync(fixture, tenant: fixture.Tenant, purpose: SetupPurpose.Recovery);
        await gateway.InvokeAsync(new RecordSetupTestRequest { ConnectionId = fixture.Connection, Revision = working, Verification = true, Subject = "newcomer",
            Admitted = false }, AccessTransport.IssuerCompletion(next.Authority), Ct);
        var created = await gateway.InvokeAsync(new AppointAdministratorRequest { ConnectionId = fixture.Connection }, next, Ct);
        Assert.Equal(AccessAppointment.Created, created.Appointment);
        await using (var db = fixture.SystemDb())
        {
            (await db.Actors.SingleAsync(x => x.ActorId == fixture.OtherActor, Ct)).State = ActorState.Disabled;
            await db.SaveChangesAsync(Ct);
        }
        var refused = await SetupSessionAsync(fixture, tenant: fixture.Tenant, purpose: SetupPurpose.Recovery);
        await gateway.InvokeAsync(new RecordSetupTestRequest { ConnectionId = fixture.Connection, Revision = working, Verification = true, Subject = "other",
            Admitted = true }, AccessTransport.IssuerCompletion(refused.Authority), Ct);
        Assert.True((await gateway.InvokeAsync(new GetSetupStatusRequest(), refused, Ct)).Test!.ActorDisabled);
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(new AppointAdministratorRequest { ConnectionId = fixture.Connection }, refused, Ct));

        await using var check = fixture.SystemDb();
        var members = await check.Memberships.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant).ToListAsync(Ct);
        var restored = members.Single(x => x.ActorId == fixture.OtherActor);
        Assert.Equal((MembershipRole.Administrator, MembershipState.Active, (DateTimeOffset?)null), (restored.Role, restored.State, restored.RemovedAt));
        Assert.Equal(MembershipRole.Administrator, members.Single(x => x.ActorId == created.ActorId).Role);
        Assert.Equal([RecoveryAppointment.Created, RecoveryAppointment.Restored], (await check.AuditEvents.IgnoreQueryFilters()
                .Where(x => x.TenantId == fixture.Tenant && x.Action == AuditActions.RecoveryAppointed.Name).Select(x => x.Detail!).ToListAsync(Ct))
            .Select(x => JsonSerializer.Deserialize<RecoveryAppointedDetail>(x, JsonSerializerOptions.Web)!.Appointment).Order());
    }

    [Fact]
    public async Task Recovery_lets_a_directory_sync_or_detaches_it_before_appointing_a_person_the_directory_keeps_out()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var (directory, kim, now) = (Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        await using (var db = fixture.SystemDb())
        {
            // The directory requires provisioning for the fixture's connection. It deactivated the other member and never provisioned Kim.
            db.ScimDirectories.Add(new()
            {
                TenantId = fixture.Tenant, DirectoryId = directory, ConnectionId = fixture.Connection, Preset = SignInTemplate.Generic, State = ScimDirectoryState.Required,
                Issuer = IdentityFixture.Issuer, SubjectMapping = SignInSubjectMapping.Subject, CreatedAt = now, CreatedByActorId = fixture.Actor, ProvenAt = now,
                ProvenByActorId = fixture.Actor, ProvenIdentityRevision = 1, ProvenUserId = Guid.NewGuid()
            });
            db.ScimDirectoryUsers.Add(new()
            {
                TenantId = fixture.Tenant, DirectoryId = directory, UserId = Guid.NewGuid(), UserName = "other", UserNameKey = "other", ExternalId = "other",
                Subject = "other", ActorId = fixture.OtherActor, Active = false, CreatedAt = now, UpdatedAt = now
            });
            db.Actors.Add(new Actor { ActorId = kim });
            db.ExternalIdentities.AddRange(new ExternalIdentity { ActorId = fixture.OtherActor, Issuer = IdentityFixture.Issuer, Subject = "other", VerifiedAt = now },
                new ExternalIdentity { ActorId = kim, Issuer = IdentityFixture.Issuer, Subject = "kim", VerifiedAt = now });
            db.Memberships.Add(new TenantMembership { TenantId = fixture.Tenant, ActorId = kim, DisplayName = "Kim" });
            (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.OtherActor, Ct)).SourceDirectoryId = directory;
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();

        // Kim is not provisioned: appointment refuses until the directory stops requiring provisioning.
        var recovery = await VerifiedRecoveryAsync(gateway, fixture, "kim");
        var listed = Assert.Single((await gateway.InvokeAsync(new GetSetupStatusRequest(), recovery, Ct)).Directories);
        Assert.Equal((directory, fixture.Connection, AccessScimState.Required), (listed.DirectoryId, listed.ConnectionId, listed.State));
        Assert.Contains("detach", (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(new AppointAdministratorRequest { ConnectionId = fixture.Connection }, recovery, Ct).AsTask())).Message);
        await AssertFailsAsync(FailureCode.RevisionChanged, () => gateway.InvokeAsync(new SyncRecoveryDirectoryRequest
            { DirectoryId = directory, ExpectedRevision = listed.Revision + 1 }, recovery, Ct));
        var synced = await gateway.InvokeAsync(new SyncRecoveryDirectoryRequest { DirectoryId = directory, ExpectedRevision = listed.Revision }, recovery, Ct);
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(new SyncRecoveryDirectoryRequest
            { DirectoryId = directory, ExpectedRevision = synced.Revision }, recovery, Ct));
        var reactivated = await gateway.InvokeAsync(new AppointAdministratorRequest { ConnectionId = fixture.Connection }, recovery, Ct);
        Assert.Equal((kim, AccessAppointment.Reactivated), (reactivated.ActorId, reactivated.Appointment));

        // The directory deactivated the other member: appointment refuses until recovery detaches it, which suspends them in Corfedo, and the
        // appointment then clears that suspension.
        recovery = await VerifiedRecoveryAsync(gateway, fixture, "other");
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(new AppointAdministratorRequest { ConnectionId = fixture.Connection }, recovery, Ct));
        await gateway.InvokeAsync(new DetachRecoveryDirectoryRequest { DirectoryId = directory, ExpectedRevision = synced.Revision }, recovery, Ct);
        await using (var db = fixture.SystemDb())
        {
            var other = await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.OtherActor, Ct);
            Assert.Equal((MembershipState.Suspended, (Guid?)null), (other.State, other.SourceDirectoryId));
            // The directory's live users end with it.
            Assert.NotNull((await db.ScimDirectoryUsers.IgnoreQueryFilters().SingleAsync(x => x.DirectoryId == directory, Ct)).DeletedAt);
        }
        Assert.Empty((await gateway.InvokeAsync(new GetSetupStatusRequest(), recovery, Ct)).Directories);
        var appointed = await gateway.InvokeAsync(new AppointAdministratorRequest { ConnectionId = fixture.Connection }, recovery, Ct);
        Assert.Equal((fixture.OtherActor, AccessAppointment.Reactivated), (appointed.ActorId, appointed.Appointment));

        await using var check = fixture.SystemDb();
        var members = await check.Memberships.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant).ToDictionaryAsync(x => x.ActorId, Ct);
        Assert.Equal((MembershipRole.Administrator, MembershipState.Active), (members[fixture.OtherActor].Role, members[fixture.OtherActor].State));
        Assert.Equal((MembershipRole.Administrator, MembershipState.Active), (members[kim].Role, members[kim].State));
        Assert.Equal(ScimDirectoryState.Detached, (await check.ScimDirectories.IgnoreQueryFilters().SingleAsync(x => x.DirectoryId == directory, Ct)).State);
        Assert.True(await check.AuditEvents.IgnoreQueryFilters().AnyAsync(x => x.TenantId == fixture.Tenant && x.Action == AuditActions.ScimDirectoryDetached.Name, Ct));
    }

    // A recovery session whose verification sign-in through the fixture's connection proved the subject.
    private static async Task<TrustedInvocation> VerifiedRecoveryAsync(OperationInvoker gateway, IdentityFixture fixture, string subject)
    {
        var recovery = await SetupSessionAsync(fixture, tenant: fixture.Tenant, purpose: SetupPurpose.Recovery);
        var working = (await gateway.InvokeAsync(new StartSetupVerificationRequest { ConnectionId = fixture.Connection }, recovery, Ct)).WorkingRevision;
        await gateway.InvokeAsync(new RecordSetupTestRequest { ConnectionId = fixture.Connection, Revision = working, Verification = true, Subject = subject,
            Admitted = true }, AccessTransport.IssuerCompletion(recovery.Authority), Ct);
        return recovery;
    }

    private static TrustedInvocation Admin(IdentityFixture fixture) => new(AccessTransport.TestSender(), fixture.Authority);
}
