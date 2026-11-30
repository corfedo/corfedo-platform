using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Access;

[Trait("Category", "Integration")]
public sealed class MemberListingTests
{
    [Fact]
    public async Task Administrator_pages_through_current_tenant_members_in_name_order_with_stable_cursor_and_revision()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using (var db = fixture.SystemDb())
        {
            (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.OtherActor,
                TestContext.Current.CancellationToken)).DisplayName = "Invited colleague";
            var tenant = Guid.NewGuid();
            var actor = Guid.NewGuid();
            db.Tenants.Add(new() { TenantId = tenant, Name = "Other tenant", Slug = "other-tenant" });
            db.Actors.Add(new() { ActorId = actor });
            db.Memberships.Add(new() { TenantId = tenant, ActorId = actor });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var gateway = transport.Local;
        var first = await gateway.InvokeAsync(new ListMembersRequest { Limit = 1 }, fixture.Authority, TestContext.Current.CancellationToken);
        Assert.Single(first.Members);
        Assert.Equal(1, first.AccessRevision);
        Assert.NotNull(first.NextCursor);
        var second = await gateway.InvokeAsync(new ListMembersRequest { Limit = 1, Cursor = first.NextCursor }, fixture.Authority, TestContext.Current.CancellationToken);
        Assert.Single(second.Members);
        Assert.Null(second.NextCursor);
        // Named members come first, unnamed members last.
        Assert.Equal([fixture.OtherActor, fixture.Actor], first.Members.Concat(second.Members).Select(x => x.ActorId));
        Assert.Equal("Invited colleague", first.Members[0].DisplayName);
        await gateway.InvokeAsync(new ChangeMembershipRequest { ActorId = fixture.OtherActor, Role = AccessMemberRole.Member,
            State = AccessMemberState.Suspended, ExpectedAccessRevision = first.AccessRevision }, fixture.Authority, TestContext.Current.CancellationToken);
        var updated = await gateway.InvokeAsync(new ListMembersRequest(), fixture.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(2, updated.AccessRevision);
        Assert.Equal([MemberStatus.Suspended], updated.Members.Single(x => x.ActorId == fixture.OtherActor).Status);
        var cursorElsewhere = await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(new ListMembersRequest
            { Limit = 1, Cursor = first.NextCursor, Query = "colleague" }, fixture.Authority, TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.InvalidArgument, cursorElsewhere.Code);
    }

    [Fact]
    public async Task Member_listing_rechecks_management_permission_and_rejects_unbounded_pages()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var gateway = transport.Local;
        var invalid = await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(new ListMembersRequest { Limit = 101 }, fixture.Authority, TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.InvalidArgument, invalid.Code);
        await gateway.InvokeAsync(new ListMembersRequest(), fixture.Authority, TestContext.Current.CancellationToken);
        await using (var db = fixture.TenantDb())
        {
            (await db.Memberships.SingleAsync(x => x.ActorId == fixture.Actor, cancellationToken: TestContext.Current.CancellationToken)).Role = MembershipRole.Member;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var denied = await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(new ListMembersRequest(), fixture.Authority, TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.PermissionDenied, denied.Code);
    }
}
