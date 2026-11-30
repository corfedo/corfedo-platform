using System.Text.Json;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Features.Tests.Access;

/// <summary>Who manages a group's members: claims groups created and changed, and the members each source change keeps or clears.</summary>
[Trait("Category", "Integration")]
public sealed class GroupSourceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_claims_group_is_created_empty_on_a_connection_with_a_groups_claim_and_its_members_are_read_only()
    {
        await using var fixture = await ClaimsAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        // The connection must read a groups claim, and the values are distinct.
        await AssertFailsAsync(FailureCode.FailedPrecondition, () => gateway.InvokeAsync(new CreateGroupRequest { Name = "Other",
            Claims = new() { ConnectionId = fixture.OtherConnection, Values = ["a"] } }, Admin(fixture), Ct));
        await AssertFailsAsync(FailureCode.NotFound, () => gateway.InvokeAsync(new CreateGroupRequest { Name = "Other",
            Claims = new() { ConnectionId = fixture.OtherTenantConnection, Values = ["a"] } }, Admin(fixture), Ct));
        await AssertFailsAsync(FailureCode.InvalidArgument, () => gateway.InvokeAsync(new CreateGroupRequest { Name = "Other",
            Claims = new() { ConnectionId = fixture.Connection, Values = ["a", "a"] } }, Admin(fixture), Ct));

        var created = await gateway.InvokeAsync(new CreateGroupRequest { Name = "AI visitors",
            Claims = new() { ConnectionId = fixture.Connection, Values = ["visitors", "ai-visitors"] } }, Admin(fixture), Ct);
        var group = await gateway.InvokeAsync(new GetGroupRequest { GroupId = created.GroupId }, Admin(fixture), Ct);
        Assert.Equal((AccessGroupSource.SignInClaims, (Guid?)fixture.Connection, "Sign in", 0), (group.Group.Source, group.Group.SourceConnectionId,
            group.Group.SourceConnectionName, group.Group.MemberCount));
        Assert.Equal(["ai-visitors", "visitors"], group.ClaimValues);
        var listed = (await gateway.InvokeAsync(new ListGroupsRequest { Query = "AI" }, Admin(fixture), Ct)).Groups.Single();
        Assert.Equal((AccessGroupSource.SignInClaims, "Sign in"), (listed.Source, listed.SourceConnectionName));
        Assert.Equal(AccessGroupSource.Manual, (await gateway.InvokeAsync(new GetGroupRequest { GroupId = fixture.Group }, Admin(fixture), Ct)).Group.Source);
        await AssertFailsAsync(FailureCode.FailedPrecondition, () => gateway.InvokeAsync(new ChangeGroupMembersRequest { GroupId = created.GroupId,
            Add = [fixture.OtherActor], ExpectedRevision = created.Revision }, Admin(fixture), Ct));

        // Deleting the group deletes its claim values with it.
        await gateway.InvokeAsync(new DeleteGroupRequest { GroupId = created.GroupId, ExpectedRevision = created.Revision }, Admin(fixture), Ct);
        await using var check = fixture.SystemDb();
        Assert.False(await check.GroupClaimValues.IgnoreQueryFilters().AnyAsync(Ct));
        var audit = await check.AuditEvents.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.Action == AuditActions.GroupChanged.Name, Ct);
        Assert.Equal("sign_in_claims", JsonDocument.Parse(audit.Detail!).RootElement.GetProperty("source").GetProperty("to").GetString());
        Assert.Equal(fixture.Connection.ToString("D"), await ConnectionReferenceAsync(check, audit));
    }

    [Fact]
    public async Task Changing_the_source_clears_members_for_a_claims_target_unless_it_only_adds_values_and_keeps_them_for_manual()
    {
        await using var fixture = await ClaimsAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var group = await gateway.InvokeAsync(new GetGroupRequest { GroupId = fixture.Group }, Admin(fixture), Ct);
        Assert.Equal(1, group.Group.MemberCount);
        var change = new ChangeGroupSourceRequest { GroupId = fixture.Group, ExpectedRevision = group.Group.Revision,
            Claims = new() { ConnectionId = fixture.Connection, Values = ["engineering"] } };

        // Manual to claims: the members are cleared and refill at sign-in.
        var claims = await gateway.InvokeAsync(change, Admin(fixture), Ct);
        Assert.Equal((1, group.AccessRevision + 1), (claims.RemovedMemberCount, claims.AccessRevision));
        Assert.Equal((0, "engineering"), await MembersAndValuesAsync(gateway, fixture));
        // The same source changes nothing.
        var same = await gateway.InvokeAsync(change with { ExpectedRevision = claims.Revision }, Admin(fixture), Ct);
        Assert.Equal((claims.Revision, claims.AccessRevision, 0), (same.Revision, same.AccessRevision, same.RemovedMemberCount));

        // Adding a value keeps the members; removing one clears them.
        await AddMemberAsync(fixture);
        var added = await gateway.InvokeAsync(change with { ExpectedRevision = claims.Revision,
            Claims = new() { ConnectionId = fixture.Connection, Values = ["engineering", "platform"] } }, Admin(fixture), Ct);
        Assert.Equal((1, "engineering,platform"), await MembersAndValuesAsync(gateway, fixture));
        var narrowed = await gateway.InvokeAsync(change with { ExpectedRevision = added.Revision,
            Claims = new() { ConnectionId = fixture.Connection, Values = ["platform"] } }, Admin(fixture), Ct);
        Assert.Equal((1, (0, "platform")), (narrowed.RemovedMemberCount, await MembersAndValuesAsync(gateway, fixture)));

        // Another connection replaces the values and clears the members.
        await using (var db = fixture.SystemDb())
        {
            await db.SignInConnectionRevisions.IgnoreQueryFilters().Where(x => x.ConnectionId == fixture.OtherConnection)
                .ExecuteUpdateAsync(x => x.SetProperty(r => r.GroupsClaim, "roles").SetProperty(r => r.GroupsClaimAbsent, SignInGroupsAbsence.Error), Ct);
        }
        await AddMemberAsync(fixture);
        var moved = await gateway.InvokeAsync(change with { ExpectedRevision = narrowed.Revision,
            Claims = new() { ConnectionId = fixture.OtherConnection, Values = ["platform"] } }, Admin(fixture), Ct);
        Assert.Equal((1, (0, "platform")), (moved.RemovedMemberCount, await MembersAndValuesAsync(gateway, fixture)));
        Assert.Equal(fixture.OtherConnection, (await gateway.InvokeAsync(new GetGroupRequest { GroupId = fixture.Group }, Admin(fixture), Ct)).Group.SourceConnectionId);

        // Claims to manual keeps the members as a manual list, which administrators edit again.
        await AddMemberAsync(fixture);
        var manual = await gateway.InvokeAsync(change with { ExpectedRevision = moved.Revision, Claims = null }, Admin(fixture), Ct);
        Assert.Equal((0, (1, "")), (manual.RemovedMemberCount, await MembersAndValuesAsync(gateway, fixture)));
        await gateway.InvokeAsync(new ChangeGroupMembersRequest { GroupId = fixture.Group, Remove = [fixture.Actor], ExpectedRevision = manual.Revision }, Admin(fixture), Ct);

        await using var check = fixture.SystemDb();
        var details = await check.AuditEvents.IgnoreQueryFilters()
            .Where(x => x.TenantId == fixture.Tenant && x.Action == AuditActions.GroupChanged.Name).OrderBy(x => x.CreatedAt).ToListAsync(Ct);
        Assert.Equal([(1, "sign_in_claims"), (0, null), (1, null), (1, null), (0, "manual")], details.Select(x => JsonDocument.Parse(x.Detail!).RootElement)
            .Select(x => (x.GetProperty("membersCleared").GetInt32(), x.TryGetProperty("source", out var source) ? source.GetProperty("to").GetString() : null)));
        // Leaving the claims source names the connection it leaves.
        Assert.Equal(fixture.OtherConnection.ToString("D"), await ConnectionReferenceAsync(check, details[^1]));
    }

    // The fixture's connection reads a groups claim; the administrator's group has the administrator as its member.
    private static async Task<IdentityFixture> ClaimsAsync()
    {
        var fixture = await AccessTestData.AdministratorAsync();
        await using var db = fixture.SystemDb();
        await db.SignInConnectionRevisions.IgnoreQueryFilters().Where(x => x.ConnectionId == fixture.Connection)
            .ExecuteUpdateAsync(x => x.SetProperty(r => r.GroupsClaim, "groups").SetProperty(r => r.GroupsClaimAbsent, SignInGroupsAbsence.NoGroups), Ct);
        (await db.Groups.IgnoreQueryFilters().SingleAsync(x => x.GroupId == fixture.Group, Ct)).Name = "Engineering";
        await db.SaveChangesAsync(Ct);
        return fixture;
    }

    // A member a sign-in placed in the group.
    private static async Task AddMemberAsync(IdentityFixture fixture)
    {
        await using var db = fixture.SystemDb();
        db.GroupMembers.Add(new() { TenantId = fixture.Tenant, GroupId = fixture.Group, ActorId = fixture.Actor });
        await db.SaveChangesAsync(Ct);
    }

    private static Task<string> ConnectionReferenceAsync(Corfedo.Data.Context.CorfedoDbContext db, AuditEvent audit) => db.AuditEventReferences.IgnoreQueryFilters()
        .Where(x => x.AuditEventId == audit.AuditEventId && x.Role == AuditReferenceRole.Connection).Select(x => x.Key).SingleAsync(Ct);

    // The member count and the comma-separated claim values.
    private static async Task<(int, string)> MembersAndValuesAsync(OperationInvoker gateway, IdentityFixture fixture)
    {
        var group = await gateway.InvokeAsync(new GetGroupRequest { GroupId = fixture.Group }, Admin(fixture), Ct);
        return (group.Group.MemberCount, string.Join(",", group.ClaimValues));
    }

    private static async Task AssertFailsAsync<T>(FailureCode code, Func<ValueTask<T>> call) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<OperationFailure>(() => call().AsTask())).Code);

    private static TrustedInvocation Admin(IdentityFixture fixture) => new(AccessTransport.TestSender(), fixture.Authority);

    private static async Task<IHost> StartAsync(IdentityFixture fixture)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway);
        await host.StartAsync(Ct);
        return host;
    }
}
