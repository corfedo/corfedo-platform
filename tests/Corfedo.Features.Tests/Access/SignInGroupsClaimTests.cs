using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Access.SignIn;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Features.Tests.Access;

/// <summary>A sign-in connection's groups claim: what a test sign-in shows, and the changes refused while the connection owns claims groups.</summary>
[Trait("Category", "Integration")]
public sealed class SignInGroupsClaimTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_test_sign_in_shows_the_groups_and_unmapped_values_and_a_candidate_cannot_drop_the_groups_claim_of_owned_groups()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var detail = await gateway.InvokeAsync(new GetSignInConnectionRequest { ConnectionId = fixture.Connection }, Admin(fixture), Ct);
        var working = detail.Working!.Settings;
        // A groups claim names what its absence means.
        await AssertFailsAsync(FailureCode.InvalidArgument, () => gateway.InvokeAsync(new ChangeSignInConnectionRequest { ConnectionId = fixture.Connection,
            ExpectedRevision = detail.Connection.Revision, Name = "Sign in", Configuration = working with { GroupsClaim = "groups" } }, Admin(fixture), Ct));
        await gateway.InvokeAsync(new ChangeSignInConnectionRequest { ConnectionId = fixture.Connection, ExpectedRevision = detail.Connection.Revision,
            Name = "Sign in", Configuration = working with { GroupsClaim = "groups", GroupsClaimAbsent = AccessGroupsAbsence.NoGroups } }, Admin(fixture), Ct);
        // A candidate's groups claim is enough to set up claims groups before activation.
        var visitors = await gateway.InvokeAsync(new CreateGroupRequest { Name = "AI visitors",
            Claims = new() { ConnectionId = fixture.Connection, Values = ["ai-visitors"] } }, Admin(fixture), Ct);

        var record = new RecordSignInTestRequest { ConnectionId = fixture.Connection, CandidateRevision = 2, Subject = "visitor", Admitted = true,
            GroupValues = ["zeta", "ai-visitors", "alpha"] };
        var tested = await gateway.InvokeAsync(record, AccessTransport.IssuerCompletion(fixture.Authority), Ct);
        var test = (await gateway.InvokeAsync(new GetSignInConnectionRequest { ConnectionId = fixture.Connection }, Admin(fixture), Ct)).LastTest!;
        Assert.Equal([(visitors.GroupId, "AI visitors")], test.Groups!.Select(x => (x.GroupId, x.Name)));
        Assert.Equal(["alpha", "zeta"], test.UnmappedGroupValues);
        Assert.Null(test.GroupsError);
        // A claim that could not be read is shown as the error, without groups.
        await gateway.InvokeAsync(record with { GroupValues = null, GroupsError = AccessGroupsError.Overage }, AccessTransport.IssuerCompletion(fixture.Authority), Ct);
        test = (await gateway.InvokeAsync(new GetSignInConnectionRequest { ConnectionId = fixture.Connection }, Admin(fixture), Ct)).LastTest!;
        Assert.Equal(((IReadOnlyList<SignInTestGroup>?)null, 0, AccessGroupsError.Overage), (test.Groups, test.UnmappedGroupValues.Count, test.GroupsError));
        tested = await gateway.InvokeAsync(record, AccessTransport.IssuerCompletion(fixture.Authority), Ct);
        var activated = await gateway.InvokeAsync(new ActivateSignInConnectionRequest { ConnectionId = fixture.Connection, ExpectedRevision = tested.Revision },
            Admin(fixture), Ct);

        // Without the groups claim the group would have no source of members: activating that candidate and removing the connection are refused.
        await gateway.InvokeAsync(new ChangeSignInConnectionRequest { ConnectionId = fixture.Connection, ExpectedRevision = activated.Revision,
            Name = "Sign in", Configuration = working }, Admin(fixture), Ct);
        tested = await gateway.InvokeAsync(record with { CandidateRevision = 3, GroupValues = null }, AccessTransport.IssuerCompletion(fixture.Authority), Ct);
        var refused = await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new ActivateSignInConnectionRequest
            { ConnectionId = fixture.Connection, ExpectedRevision = tested.Revision }, Admin(fixture), Ct).AsTask());
        Assert.Equal(FailureCode.Conflict, refused.Code);
        Assert.Contains("AI visitors", refused.Message);
        refused = await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new RemoveSignInConnectionRequest
            { ConnectionId = fixture.Connection, ExpectedRevision = tested.Revision }, Admin(fixture), Ct).AsTask());
        Assert.Equal(FailureCode.Conflict, refused.Code);
        Assert.Contains("AI visitors", refused.Message);
    }

    [Fact]
    public async Task Managed_configuration_cannot_drop_the_groups_claim_of_owned_groups_and_disabling_keeps_the_members()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using (var db = fixture.SystemDb())
        {
            (await db.Installations.SingleAsync(Ct)).SingleTenant = true;
            await db.SaveChangesAsync(Ct);
        }
        using var encryption = new SecretEncryption("test", new Dictionary<string, byte[]> { ["test"] = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32) });
        async Task<ManagedConnectionsResult> ApplyAsync(params ManagedConnectionEntry[] entries)
        {
            await using var db = fixture.SystemDb();
            return await ManagedConnections.ApplyAsync(db, encryption, 
                new() { Connections = entries }, entries.ToDictionary(x => x.Key, _ => "managed-secret"u8.ToArray()), Ct);
        }
        var entry = new ManagedConnectionEntry { Key = "github", Name = "GitHub", Issuer = "https://keycloak.example.test/realms/github", ClientId = "corfedo",
            ClientSecretFile = "github.secret", GroupsClaim = "groups", GroupsClaimAbsent = AccessGroupsAbsence.Error };
        Assert.Equal(1, (await ApplyAsync(entry)).Created);
        Guid managed;
        await using (var db = fixture.SystemDb())
            managed = (await db.SignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ManagedKey == "github", Ct)).ConnectionId;
        using (var host = await StartAsync(fixture))
        {
            var group = await host.Services.GetRequiredService<OperationInvoker>().InvokeAsync(new CreateGroupRequest { Name = "AI visitors",
                Claims = new() { ConnectionId = managed, Values = ["ai-visitors"] } }, Admin(fixture), Ct);
            await using var db = fixture.SystemDb();
            db.GroupMembers.Add(new() { TenantId = fixture.Tenant, GroupId = group.GroupId, ActorId = fixture.OtherActor });
            await db.SaveChangesAsync(Ct);
        }

        var refused = await Assert.ThrowsAsync<OperationFailure>(() => ApplyAsync(entry with { GroupsClaim = null, GroupsClaimAbsent = null }));
        Assert.Equal(FailureCode.Conflict, refused.Code);
        Assert.Contains("AI visitors", refused.Message);
        Assert.Equal(1, (await ApplyAsync(entry with { GroupsClaimAbsent = AccessGroupsAbsence.NoGroups })).Changed);
        Assert.Equal(1, (await ApplyAsync()).Disabled);
        await using var check = fixture.SystemDb();
        var revision = await check.SignInConnectionRevisions.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == managed, Ct);
        Assert.Equal(("groups", (SignInGroupsAbsence?)SignInGroupsAbsence.NoGroups), (revision.GroupsClaim, revision.GroupsClaimAbsent));
        Assert.True(await check.GroupMembers.IgnoreQueryFilters().AnyAsync(x => x.ActorId == fixture.OtherActor, Ct));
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
