using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Features.Tests.Access.Scim;

/// <summary>Pending handovers of groups to a directory, and a directory group returned to administrators.</summary>
[Trait("Category", "Integration")]
public sealed class ScimGroupHandoverTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly string EntraIssuer = $"https://login.microsoftonline.com/{Guid.Parse("8f0f43b5-2a77-4d4b-9a49-21d7b9b0c7a1"):D}/v2.0";

    [Fact]
    public async Task Administrators_offer_groups_by_object_id_or_name_and_an_offered_group_keeps_its_source_until_withdrawn()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var connection = await AddEntraConnectionAsync(fixture);
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var directory = (await gateway.InvokeAsync(new CreateScimDirectoryRequest { ConnectionId = connection }, Admin(fixture), Ct)).DirectoryId;
        var objectId = Guid.NewGuid();
        var byObjectId = await AddGroupAsync(fixture, "Engineering", GroupSourceKind.SignInClaims, connection, objectId.ToString("D").ToUpperInvariant());
        // Entra ID can put group names in the claim; such a value never equals an object ID.
        var byName = await AddGroupAsync(fixture, "Sales", GroupSourceKind.SignInClaims, connection, "Sales");
        var manual = await AddGroupAsync(fixture, "Support", GroupSourceKind.Manual);
        var managed = await AddGroupAsync(fixture, "Directory", GroupSourceKind.Directory, directory: directory);

        await AssertFailsAsync([FailureCode.PermissionDenied, FailureCode.NotFound],
            () => gateway.InvokeAsync(new CreateScimGroupHandoverRequest { DirectoryId = directory, GroupId = manual }, Other(fixture), Ct));
        var exact = (await gateway.InvokeAsync(new CreateScimGroupHandoverRequest { DirectoryId = directory, GroupId = byObjectId }, Admin(fixture), Ct)).Handover;
        Assert.Equal((AccessScimHandoverMatch.ObjectId, (string?)objectId.ToString("D")), (exact.Match, exact.ExternalId));
        // Another claims group with the same object ID cannot be offered too: a request carrying it would reach both.
        var sameObjectId = await AddGroupAsync(fixture, "Engineering copy", GroupSourceKind.SignInClaims, connection, objectId.ToString("D"));
        await AssertFailsAsync([FailureCode.Conflict],
            () => gateway.InvokeAsync(new CreateScimGroupHandoverRequest { DirectoryId = directory, GroupId = sameObjectId }, Admin(fixture), Ct));
        var named = (await gateway.InvokeAsync(new CreateScimGroupHandoverRequest { DirectoryId = directory, GroupId = byName }, Admin(fixture), Ct)).Handover;
        Assert.Equal((AccessScimHandoverMatch.Name, (string?)null), (named.Match, named.ExternalId));
        await gateway.InvokeAsync(new CreateScimGroupHandoverRequest { DirectoryId = directory, GroupId = manual }, Admin(fixture), Ct);
        await AssertFailsAsync([FailureCode.AlreadyExists],
            () => gateway.InvokeAsync(new CreateScimGroupHandoverRequest { DirectoryId = directory, GroupId = manual }, Admin(fixture), Ct));
        await AssertFailsAsync([FailureCode.FailedPrecondition],
            () => gateway.InvokeAsync(new CreateScimGroupHandoverRequest { DirectoryId = directory, GroupId = managed }, Admin(fixture), Ct));
        var summary = (await gateway.InvokeAsync(new GetScimDirectoryRequest { ConnectionId = connection }, Admin(fixture), Ct)).Directory!;
        Assert.Equal(new[] { byObjectId, byName, manual }.Order(), summary.Handovers.Select(x => x.GroupId).Order());
        // The group reads name the offer and the directory group's source.
        var offeredGroup = await gateway.InvokeAsync(new GetGroupRequest { GroupId = byName }, Admin(fixture), Ct);
        Assert.Equal((directory, "Entra ID", AccessScimHandoverMatch.Name), (offeredGroup.Handover!.Directory.DirectoryId, offeredGroup.Handover.Directory.ConnectionName,
            offeredGroup.Handover.Match));
        var directoryGroup = (await gateway.InvokeAsync(new GetGroupRequest { GroupId = managed }, Admin(fixture), Ct)).Group;
        Assert.Equal((AccessGroupSource.Directory, directory, AccessSignInTemplate.EntraId),
            (directoryGroup.Source, directoryGroup.SourceDirectory!.DirectoryId, directoryGroup.SourceDirectory.Preset));
        Assert.Equal((AccessGroupSource.Directory, (Guid?)directory), (await gateway.InvokeAsync(new ListGroupsRequest { Query = "Directory" }, Admin(fixture), Ct))
            .Groups.Where(x => x.GroupId == managed).Select(x => (x.Source, x.SourceDirectory?.DirectoryId)).Single());

        // A source change would leave the handover's match stale, so the offer is withdrawn first.
        await AssertFailsAsync([FailureCode.FailedPrecondition],
            () => gateway.InvokeAsync(new ChangeGroupSourceRequest { GroupId = byObjectId, ExpectedRevision = 1 }, Admin(fixture), Ct));
        await gateway.InvokeAsync(new DeleteScimGroupHandoverRequest { DirectoryId = directory, GroupId = byObjectId }, Admin(fixture), Ct);
        await gateway.InvokeAsync(new ChangeGroupSourceRequest { GroupId = byObjectId, ExpectedRevision = 1 }, Admin(fixture), Ct);
        // Deleting an offered group deletes its handover.
        await gateway.InvokeAsync(new DeleteGroupRequest { GroupId = manual, ExpectedRevision = 1 }, Admin(fixture), Ct);

        await using var db = fixture.SystemDb();
        Assert.Equal([byName], await db.ScimGroupHandovers.IgnoreQueryFilters().Select(x => x.GroupId).ToListAsync(Ct));
        Assert.Equal(["scim.handover.created", "scim.handover.created", "scim.handover.created", "scim.handover.deleted"],
            (await db.AuditEvents.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant && x.Action.StartsWith("scim.handover.")).Select(x => x.Action)
                .ToListAsync(Ct)).Order());
    }

    [Fact]
    public async Task A_directory_group_made_manual_keeps_its_members_and_leaves_the_directory()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var connection = await AddEntraConnectionAsync(fixture);
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var directory = (await gateway.InvokeAsync(new CreateScimDirectoryRequest { ConnectionId = connection }, Admin(fixture), Ct)).DirectoryId;
        var group = await AddGroupAsync(fixture, "Engineering", GroupSourceKind.Directory, directory: directory, member: fixture.OtherActor);
        await AssertFailsAsync([FailureCode.FailedPrecondition], () => gateway.InvokeAsync(new ChangeGroupRequest
            { GroupId = group, Name = "Renamed", ExpectedRevision = 1 }, Admin(fixture), Ct));
        await AssertFailsAsync([FailureCode.FailedPrecondition], () => gateway.InvokeAsync(new ChangeGroupMembersRequest
            { GroupId = group, Add = [], Remove = [fixture.OtherActor], ExpectedRevision = 1 }, Admin(fixture), Ct));

        var changed = await gateway.InvokeAsync(new ChangeGroupSourceRequest { GroupId = group, ExpectedRevision = 1 }, Admin(fixture), Ct);
        Assert.Equal(0, changed.RemovedMemberCount);
        await using var db = fixture.SystemDb();
        var stored = await db.Groups.IgnoreQueryFilters().SingleAsync(x => x.GroupId == group, Ct);
        Assert.Equal((GroupSourceKind.Manual, (Guid?)null, (string?)null), (stored.SourceKind, stored.SourceDirectoryId, stored.ExternalId));
        Assert.Equal([fixture.OtherActor], await db.GroupMembers.IgnoreQueryFilters().Where(x => x.GroupId == group).Select(x => x.ActorId).ToListAsync(Ct));
        var entry = await db.AuditEvents.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant && x.Action == "group.changed").SingleAsync(Ct);
        Assert.Contains("\"directory\"", entry.Detail!);
        Assert.True(await db.AuditEventReferences.IgnoreQueryFilters().AnyAsync(x => x.AuditEventId == entry.AuditEventId && x.Role == AuditReferenceRole.Directory
            && x.Key == directory.ToString("D"), Ct));
    }

    [Fact]
    public async Task An_administrator_deleting_a_directory_group_audits_it_with_the_directory()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var connection = await AddEntraConnectionAsync(fixture);
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var directory = (await gateway.InvokeAsync(new CreateScimDirectoryRequest { ConnectionId = connection }, Admin(fixture), Ct)).DirectoryId;
        var group = await AddGroupAsync(fixture, "Engineering", GroupSourceKind.Directory, directory: directory, member: fixture.OtherActor);

        await gateway.InvokeAsync(new DeleteGroupRequest { GroupId = group, ExpectedRevision = 1 }, Admin(fixture), Ct);

        await using var db = fixture.SystemDb();
        var entry = await db.AuditEvents.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant && x.Action == "group.deleted").SingleAsync(Ct);
        Assert.True(await db.AuditEventReferences.IgnoreQueryFilters().AnyAsync(x => x.AuditEventId == entry.AuditEventId && x.Role == AuditReferenceRole.Directory
            && x.Key == directory.ToString("D"), Ct));
    }

    private static async Task<Guid> AddEntraConnectionAsync(IdentityFixture fixture)
    {
        await using var db = fixture.SystemDb();
        var connection = fixture.AddConnection(db, fixture.Tenant, EntraIssuer, allowed: false, name: "Entra ID");
        var revision = db.SignInConnectionRevisions.Local.Single(x => x.ConnectionId == connection);
        (revision.Template, revision.SubjectMapping) = (SignInTemplate.EntraId, SignInSubjectMapping.EntraObjectId);
        await db.SaveChangesAsync(Ct);
        return connection;
    }

    private static async Task<Guid> AddGroupAsync(IdentityFixture fixture, string name, GroupSourceKind kind, Guid? connection = null, string? claim = null,
        Guid? directory = null, Guid? member = null)
    {
        await using var db = fixture.SystemDb();
        var group = new Group
        {
            GroupId = Guid.NewGuid(), TenantId = fixture.Tenant, Name = name, SourceKind = kind, SourceConnectionId = connection, SourceDirectoryId = directory,
            ExternalId = directory is null ? null : Guid.NewGuid().ToString("D")
        };
        db.Groups.Add(group);
        await db.SaveChangesAsync(Ct);
        if (claim is not null) db.GroupClaimValues.Add(new() { TenantId = fixture.Tenant, GroupId = group.GroupId, ClaimValue = claim });
        if (member is { } actor) db.GroupMembers.Add(new() { TenantId = fixture.Tenant, GroupId = group.GroupId, ActorId = actor });
        await db.SaveChangesAsync(Ct);
        return group.GroupId;
    }

    private static async Task AssertFailsAsync<T>(FailureCode[] codes, Func<ValueTask<T>> call) =>
        Assert.Contains((await Assert.ThrowsAsync<OperationFailure>(() => call().AsTask())).Code, codes);

    private static TrustedInvocation Admin(IdentityFixture fixture) => new(AccessTransport.TestSender(), fixture.Authority);

    private static TrustedInvocation Other(IdentityFixture fixture) =>
        new(AccessTransport.TestSender(), fixture.Authority with { ActorId = fixture.OtherActor, ContinuityId = Guid.NewGuid() });

    private static async Task<IHost> StartAsync(IdentityFixture fixture)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway, profile: AccessTestHost.Gateway);
        await host.StartAsync(Ct);
        return host;
    }
}
