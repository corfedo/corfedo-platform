using System.Text.RegularExpressions;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Corfedo.Testing.Application.Execution;

namespace Corfedo.Features.Tests.Access;

// Tenant authorization reloads only the subjects that change rows name, and installs a delta only when every access and
// catalogue revision it can see has its row. Every writer of those revisions therefore records the row in its transaction.
[Trait("Category", "Integration")]
public sealed partial class ChangeAnnouncementTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Every C# writer of an access or catalogue row; the theory below runs each one. Setup records the first tenant access row and the
    // administrator appointment (SetupTests covers them), deployment-managed sign-in connections their allowed-set change
    // (SignInConnectionTests covers it), admission the claims groups it reconciles (AdmissionTests covers it), SCIM provisioning its members'
    // and groups' changes (ScimUsersEndpointTests, ScimProvisioningTests and ScimGroupsEndpointTests cover them), a directory's Required state
    // the members it keeps out (ScimCoverageTests covers it), detachment its members and groups (ScimDetachmentTests covers it), group
    // deletion its group
    // (GroupWriteHandlers deletes through it). The catalogue's writers record their rows through RepositoryCatalogue; CatalogueRevisionTests
    // covers discovery and build renames.
    private static readonly (string File, ChangeKind Kind, string Case)[] Writers =
    [
        ("src/Corfedo.Features/Access/ChangeMembershipHandler.cs", ChangeKind.MemberAccess, "membership"),
        ("src/Corfedo.Features/Access/Members/AdmitMembershipHandler.cs", ChangeKind.MemberAccess, "admission"),
        ("src/Corfedo.Features/Access/Members/AdmitMembershipHandler.cs", ChangeKind.GroupAccess, "admission-groups"),
        ("src/Corfedo.Features/Access/Members/AllowMemberRejoinHandler.cs", ChangeKind.MemberAccess, "member-allow-rejoin"),
        ("src/Corfedo.Features/Access/Members/MemberRemoval.cs", ChangeKind.MemberAccess, "member-remove"),
        ("src/Corfedo.Features/Access/Scim/Users/ScimUserProvisioning.cs", ChangeKind.MemberAccess, "scim-user"),
        ("src/Corfedo.Features/Access/Scim/ScimCoverage.cs", ChangeKind.MemberAccess, "scim-coverage"),
        ("src/Corfedo.Features/Access/Scim/ScimDirectoryLifecycle.cs", ChangeKind.MemberAccess, "scim-detach-members"),
        ("src/Corfedo.Features/Access/Scim/ScimDirectoryLifecycle.cs", ChangeKind.GroupAccess, "scim-detach-groups"),
        ("src/Corfedo.Features/Access/Groups/GroupAdministration.cs", ChangeKind.MemberAccess, "group-members"),
        ("src/Corfedo.Features/Access/Groups/GroupWriteHandlers.cs", ChangeKind.GroupAccess, "group-write"),
        ("src/Corfedo.Features/Access/Groups/GroupRemoval.cs", ChangeKind.GroupAccess, "group-delete"),
        ("src/Corfedo.Features/Access/Scim/Groups/ScimGroupHandlers.cs", ChangeKind.GroupAccess, "scim-group"),
        ("src/Corfedo.Identity/Policies/SetMemberApiKeyPolicyHandler.cs", ChangeKind.MemberAccess, "member-api-keys"),
        ("src/Corfedo.Identity/ServiceAccounts/ServiceAccountMutation.cs", ChangeKind.MemberAccess, "service-account-create"),
        ("src/Corfedo.Identity/ServiceAccounts/ChangeServiceAccountHandler.cs", ChangeKind.MemberAccess, "service-account-change"),
        ("src/Corfedo.Identity/Policies/SetTenantApiKeyPolicyHandler.cs", ChangeKind.TenantAccess, "tenant-api-keys"),
        ("src/Corfedo.Identity/Policies/ClientPolicyHandlers.cs", ChangeKind.TenantAccess, "client-policy"),
        ("src/Corfedo.Identity/NetworkPolicies/NetworkPolicyHandlers.cs", ChangeKind.TenantAccess, "network-policy"),
        ("src/Corfedo.Features/Access/RepositoryAccess/RepositoryAccessWriteHandlers.cs", ChangeKind.MemberAccess, "repository-binding-user"),
        ("src/Corfedo.Features/Access/RepositoryAccess/RepositoryAccessWriteHandlers.cs", ChangeKind.GroupAccess, "repository-binding-group"),
        ("src/Corfedo.Features/Access/RepositoryAccess/RepositoryAccessWriteHandlers.cs", ChangeKind.TenantAccess, "base-repository-role"),
        ("src/Corfedo.Features/Access/SignIn/SignInConnectionChanges.cs", ChangeKind.TenantAccess, "sign-in-allowed"),
        ("src/Corfedo.Features/Access/SignIn/ManagedSignInConnections.cs", ChangeKind.TenantAccess, "managed-sign-in"),
        ("src/Corfedo.Features/Access/Setup/SetupWorkspaceHandlers.cs", ChangeKind.TenantAccess, "setup"),
        ("src/Corfedo.Features/Access/Setup/SetupIdentities.cs", ChangeKind.MemberAccess, "setup-appointment"),
        ("src/Corfedo.Features/Repositories/Catalogue/RepositoryCatalogue.cs", ChangeKind.Catalogue, "repository-indexing"),
        ("src/Corfedo.Features/Repositories/Catalogue/RepositoryCatalogue.cs", ChangeKind.SavedContext, "saved-context")
    ];

    // Files that advance the tenant access revision; each must record its row through a listed writer.
    private static readonly string[] RevisionAdvances =
    [
        "src/Corfedo.Features/Access/TenantAccessRevisionUpdater.cs", "src/Corfedo.Identity/Policies/SetMemberApiKeyPolicyHandler.cs",
        "src/Corfedo.Identity/ServiceAccounts/ServiceAccountMutation.cs", "src/Corfedo.Identity/ServiceAccounts/ChangeServiceAccountHandler.cs",
        "src/Corfedo.Features/Access/RepositoryAccess/RepositoryAccessWriteHandlers.cs",
        "src/Corfedo.Features/Access/SignIn/SignInConnectionChanges.cs", "src/Corfedo.Features/Access/SignIn/ManagedSignInConnections.cs",
        "src/Corfedo.Features/Access/Setup/SetupWorkspaceHandlers.cs", "src/Corfedo.Features/Access/Setup/SetupIdentities.cs"
    ];

    [Fact]
    public void Every_access_and_catalogue_writer_is_listed()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "Corfedo.slnx"))) root = root.Parent!;
        var recorded = new List<(string, ChangeKind)>();
        var advances = new List<string>();
        var tenantStates = new List<string>();
        foreach (var path in Directory.EnumerateFiles(Path.Combine(root.FullName, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var file = Path.GetRelativePath(root.FullName, path).Replace('\\', '/');
            if (file.Contains("/obj/", StringComparison.Ordinal) || file.Contains("/bin/", StringComparison.Ordinal)) continue;
            var text = File.ReadAllText(path);
            foreach (Match match in Announcement().Matches(text))
                if (Enum.Parse<ChangeKind>(match.Groups["kind"].Value) is var kind && Revisioned.Contains(kind)) recorded.Add((file, kind));
            if (text.Contains("access.Revision = checked(access.Revision + 1)", StringComparison.Ordinal)) advances.Add(file);
            if (TenantStateWrite().IsMatch(text)) tenantStates.Add(file);
        }
        // A workspace's state reaches the snapshots that admit its requests, such as the SCIM verification source, only through its
        // TenantAccess row: whatever writes the state records one.
        Assert.Contains("src/Corfedo.Features/Access/Setup/SetupWorkspaceHandlers.cs", tenantStates);
        Assert.All(tenantStates, file => Assert.Contains((file, ChangeKind.TenantAccess), Writers.Select(x => (x.File, x.Kind))));
        Assert.Equal(Writers.Select(x => (x.File, x.Kind)).Order(), recorded.Distinct().Order());
        Assert.Equal(RevisionAdvances.Order(), advances.Order());
    }

    private static readonly ChangeKind[] Revisioned = [ChangeKind.TenantAccess, ChangeKind.MemberAccess, ChangeKind.GroupAccess,
        ChangeKind.Catalogue, ChangeKind.SavedContext];

    [GeneratedRegex(@"(?<![=!<>])=\s*(?:\w+\.)*TenantState\.\w+|SetProperty\([^;]*TenantState\.\w+")]
    private static partial Regex TenantStateWrite();

    [GeneratedRegex(@"(?:ChangeFeed\.Record\(\s*\w+|AdvanceAsync\(\s*\w+,\s*\w+),\s*ChangeKind\.(?<kind>\w+)")]
    private static partial Regex Announcement();

    [Theory]
    [InlineData("membership")]
    [InlineData("admission")]
    [InlineData("member-remove")]
    [InlineData("member-allow-rejoin")]
    [InlineData("member-api-keys")]
    [InlineData("service-account-create")]
    [InlineData("service-account-change")]
    [InlineData("tenant-api-keys")]
    [InlineData("client-policy")]
    [InlineData("network-policy")]
    [InlineData("repository-binding-user")]
    [InlineData("repository-binding-group")]
    [InlineData("base-repository-role")]
    [InlineData("sign-in-allowed")]
    [InlineData("repository-delete")]
    [InlineData("repository-indexing")]
    [InlineData("saved-context")]
    public async Task Each_writer_records_its_row_in_the_transaction_of_its_change(string writer)
    {
        Assert.True(writer == "repository-delete" || Writers.Any(x => x.Case == writer));
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var caller = fixture.Authority;
        var repository = 0L;
        Guid serviceAccount = default, group = default;
        switch (writer)
        {
            case "service-account-change":
                serviceAccount = (await gateway.InvokeAsync(new CreateServiceAccountRequest { Name = "Robot", TenantRoles = [], RepositoryReaderIds = [] },
                    Trusted(caller), Ct)).ServiceAccount.ActorId;
                break;
            case "repository-delete" or "repository-binding-user" or "repository-indexing" or "saved-context":
                repository = await CatalogTestData.AddRepositoryAsync(fixture);
                break;
            case "repository-binding-group":
                repository = await CatalogTestData.AddRepositoryAsync(fixture);
                group = (await gateway.InvokeAsync(new CreateGroupRequest { Name = "Readers" }, Trusted(caller), Ct)).GroupId;
                break;
        }
        if (writer == "member-allow-rejoin")
        {
            await using var db = fixture.SystemDb();
            var member = await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.OtherActor, Ct);
            (member.State, member.RemovedAt) = (Corfedo.Data.Entities.Identity.MembershipState.Suspended, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(Ct);
        }
        if (writer == "sign-in-allowed")
        {
            // The administrator keeps a way to sign in through the allowed connection.
            await using var db = fixture.SystemDb();
            db.ExternalIdentities.Add(new() { ActorId = fixture.Actor, Issuer = IdentityFixture.Issuer, Subject = "admin", VerifiedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        // A newcomer signed in through the workspace's connection, which has no admission conditions.
        Guid newcomer = Guid.NewGuid(), newcomerSession = Guid.NewGuid();
        if (writer == "admission")
        {
            await using var db = fixture.SystemDb();
            db.Actors.Add(new() { ActorId = newcomer });
            db.AuthenticationSessions.Add(new() { SessionId = newcomerSession, ActorId = newcomer, ConnectionId = fixture.Connection, TenantId = fixture.Tenant,
                ActorSecurityRevision = 1, IdentityRevision = 1, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) });
            await db.SaveChangesAsync(Ct);
        }
        var access = await AccessRevisionAsync(fixture);
        var expected = writer == "repository-delete" ? ChangeKind.Catalogue : Writers.Single(x => x.Case == writer).Kind;
        var catalogue = expected is ChangeKind.Catalogue or ChangeKind.SavedContext;
        // Returns the subject key the row must carry.
        async Task<string?> ChangeAsync(OperationInvoker target)
        {
            switch (writer)
            {
                case "membership":
                    await target.InvokeAsync(new ChangeMembershipRequest { ActorId = fixture.OtherActor, Role = AccessMemberRole.Member,
                        State = AccessMemberState.Suspended, ExpectedAccessRevision = access }, Trusted(caller), Ct);
                    return fixture.OtherActor.ToString("D");
                case "admission":
                    Assert.Equal(AccessAdmission.Admitted, (await target.InvokeAsync(new AdmitMembershipRequest(), AccessTransport.IssuerCompletion(caller with
                    {
                        ActorId = newcomer, ContinuityId = newcomerSession, Provenance = caller.Provenance with { CredentialReference = newcomerSession }
                    }), Ct)).Admission);
                    return newcomer.ToString("D");
                case "member-remove":
                    await target.InvokeAsync(new RemoveMemberRequest { ActorId = fixture.OtherActor, ExpectedAccessRevision = access }, Trusted(caller), Ct);
                    return fixture.OtherActor.ToString("D");
                case "member-allow-rejoin":
                    await target.InvokeAsync(new AllowMemberRejoinRequest { ActorId = fixture.OtherActor, ExpectedAccessRevision = access }, Trusted(caller), Ct);
                    return fixture.OtherActor.ToString("D");
                case "member-api-keys":
                    await target.InvokeAsync(new SetMemberApiKeyPolicyRequest { ActorId = fixture.OtherActor, PersonalApiKeys = PersonalApiKeyOverride.Denied,
                        ExpectedAccessRevision = access }, Trusted(caller), Ct);
                    return fixture.OtherActor.ToString("D");
                case "service-account-create":
                    return (await target.InvokeAsync(new CreateServiceAccountRequest { Name = "Robot", TenantRoles = [], RepositoryReaderIds = [] },
                        Trusted(caller), Ct)).ServiceAccount.ActorId.ToString("D");
                case "service-account-change":
                    await target.InvokeAsync(new ChangeServiceAccountRequest { ActorId = serviceAccount, Name = "Renamed", State = ServiceAccountState.Disabled,
                        TenantRoles = [], RepositoryReaderIds = [], ExpectedRevision = 1 }, Trusted(caller), Ct);
                    return serviceAccount.ToString("D");
                case "repository-binding-user" or "repository-binding-group":
                    var subject = writer == "repository-binding-user" ? fixture.OtherActor : group;
                    await target.InvokeAsync(new ChangeRepositoryAccessRequest { RepositoryId = repository, ExpectedAccessRevision = access,
                        Add = [new() { Kind = writer == "repository-binding-user" ? RepositoryBindingSubjectKind.User : RepositoryBindingSubjectKind.Group,
                            Id = subject, Role = AccessRepositoryRole.Reader }] }, Trusted(caller), Ct);
                    return subject.ToString("D");
                case "base-repository-role":
                    await target.InvokeAsync(new SetBaseRepositoryRoleRequest { Role = AccessBaseRepositoryRole.Reader, ExpectedAccessRevision = access },
                        Trusted(caller), Ct);
                    return null;
                case "sign-in-allowed":
                    await target.InvokeAsync(new SetAllowedSignInConnectionsRequest { Allowed = [fixture.Connection], Preferred = fixture.Connection,
                        ExpectedAccessRevision = access }, Trusted(caller), Ct);
                    return null;
                case "tenant-api-keys":
                    await target.InvokeAsync(new SetTenantApiKeyPolicyRequest { PersonalApiKeys = TenantApiKeySetting.Enabled, ExpectedRevision = 0 },
                        Trusted(caller), Ct);
                    return null;
                case "client-policy":
                    await target.InvokeAsync(new SetClientPolicyRequest { ApiAccess = ChannelAccess.AllMembers, ApiGroups = [], McpAccess = ChannelAccess.Off, McpGroups = [], McpClients = McpClientSelection.All,
                        SelectedMcpClients = [], ExpectedRevision = 0 }, Trusted(caller), Ct);
                    return null;
                case "network-policy":
                    // The list includes loopback, so a local caller is never outside it.
                    await target.InvokeAsync(new SetNetworkPolicyRequest { Networks = ["127.0.0.0/8", "::1/128", "203.0.113.0/24"], ExpectedRevision = 0 },
                        Trusted(caller), Ct);
                    return null;
                case "repository-indexing":
                    await target.InvokeAsync(new SetRepositoryIndexingRequest { RepositoryId = repository, Enabled = false, ExpectedRevision = 1 }, Trusted(caller), Ct);
                    return repository.ToString(System.Globalization.CultureInfo.InvariantCulture);
                case "saved-context":
                    return (await target.InvokeAsync(new CreateSavedContextRequest { Name = "Backend", Owner = SavedContextOwner.Workspace, RepositoryIds = [repository] },
                        Trusted(caller), Ct)).Context.ContextId.ToString("D");
                default:
                    await target.InvokeAsync(new DeleteRepositoryRequest { RepositoryId = repository, ExpectedRevision = 1 }, Trusted(caller), Ct);
                    return repository.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        var before = await RowsAsync(fixture);
        // The row exists inside the change's transaction and disappears with it.
        var rollback = new RollbackAfterSave(async (db, ct) => Assert.Contains(await db.ChangeFeed.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess])
            .Where(x => x.Id > before).ToListAsync(ct), x => x.Kind == expected));
        using (var failing = await StartAsync(fixture, rollback))
            await InvocationFailures.InternalAsync<InjectedCommitFailure>(() => ChangeAsync(failing.Services.GetRequiredService<OperationInvoker>()));
        Assert.True(rollback.Observed);
        Assert.Empty(await NewRowsAsync(fixture, before));
        var key = await ChangeAsync(gateway);
        var rows = await NewRowsAsync(fixture, before);
        var row = Assert.Single(rows, x => x.Kind == expected);
        Assert.Equal(key, row.Key);
        Assert.Equal(fixture.Tenant, row.TenantId);
        Assert.Equal(catalogue ? await CatalogueRevisionAsync(fixture) : await AccessRevisionAsync(fixture), row.Revision);
        // Only the listed kind announces the change; catalogue changes leave the tenant access revision alone.
        Assert.DoesNotContain(rows, x => x.Kind is ChangeKind.TenantAccess or ChangeKind.MemberAccess or ChangeKind.GroupAccess
            && x.Kind != expected);
        if (catalogue) Assert.Equal(access, await AccessRevisionAsync(fixture));
    }

    // The SCIM endpoint checks credentials in a snapshot of each directory, which reloads on the directory's row; every change to a
    // directory's state or credentials records it.
    [Theory]
    [InlineData("create")]
    [InlineData("credential-create")]
    [InlineData("credential-revoke")]
    [InlineData("state-set")]
    public async Task Each_scim_directory_change_records_its_row_in_the_transaction_of_its_change(string change)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var admin = Trusted(fixture.Authority);
        var directory = change == "create" ? default
            : (await gateway.InvokeAsync(new CreateScimDirectoryRequest { ConnectionId = fixture.Connection }, admin, Ct)).DirectoryId;
        var credential = change == "credential-revoke"
            ? (await gateway.InvokeAsync(new CreateScimCredentialRequest { DirectoryId = directory }, admin, Ct)).CredentialId : default;
        var revision = 0L;
        if (change == "state-set")
        {
            // A staged user's test sign-in proves the directory, which may then start syncing.
            await using (var db = fixture.SystemDb())
            {
                db.ScimDirectoryUsers.Add(new()
                {
                    TenantId = fixture.Tenant, DirectoryId = directory, UserId = Guid.NewGuid(), UserName = "admin", UserNameKey = "admin", ExternalId = "proof", Subject = "proof",
                    CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync(Ct);
            }
            revision = (await gateway.InvokeAsync(new RecordScimProofRequest { DirectoryId = directory, ConnectionId = fixture.Connection, Revision = 1, Subject = "proof" },
                AccessTransport.IssuerCompletion(fixture.Authority), Ct)).Revision;
        }
        // Returns the directory the row must name.
        async Task<Guid> ChangeAsync(OperationInvoker target)
        {
            switch (change)
            {
                case "create":
                    return (await target.InvokeAsync(new CreateScimDirectoryRequest { ConnectionId = fixture.Connection }, admin, Ct)).DirectoryId;
                case "credential-create":
                    await target.InvokeAsync(new CreateScimCredentialRequest { DirectoryId = directory }, admin, Ct);
                    return directory;
                case "credential-revoke":
                    await target.InvokeAsync(new RevokeScimCredentialRequest { DirectoryId = directory, CredentialId = credential }, admin, Ct);
                    return directory;
                default:
                    await target.InvokeAsync(new SetScimDirectoryStateRequest { DirectoryId = directory, ExpectedRevision = revision, State = AccessScimState.Syncing },
                        admin, Ct);
                    return directory;
            }
        }
        var before = await RowsAsync(fixture);
        var rollback = new RollbackAfterSave(async (db, ct) => Assert.Contains(await db.ChangeFeed.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess])
            .Where(x => x.Id > before).ToListAsync(ct), x => x.Kind == ChangeKind.ScimDirectory));
        using (var failing = await StartAsync(fixture, rollback))
            await InvocationFailures.InternalAsync<InjectedCommitFailure>(() => ChangeAsync(failing.Services.GetRequiredService<OperationInvoker>()));
        Assert.True(rollback.Observed);
        Assert.Empty(await NewRowsAsync(fixture, before));
        var changed = await ChangeAsync(gateway);
        var row = Assert.Single(await NewRowsAsync(fixture, before));
        Assert.Equal((ChangeKind.ScimDirectory, fixture.Tenant, changed.ToString("D")), (row.Kind, row.TenantId, row.Key));
        await using var check = fixture.SystemDb();
        Assert.Equal(await check.ScimDirectories.IgnoreQueryFilters().Where(x => x.DirectoryId == changed).Select(x => x.Revision).SingleAsync(Ct), row.Revision);
    }

    private static TrustedInvocation Trusted(Corfedo.Contracts.Execution.InvocationAuthority caller) => new(AccessTransport.TestSender(), caller);

    private static async Task<IHost> StartAsync(IdentityFixture fixture, IInterceptor? interceptor = null)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway, interceptor);
        await host.StartAsync(Ct);
        return host;
    }

    private static async Task<long> RowsAsync(IdentityFixture fixture)
    {
        await using var db = fixture.SystemDb();
        return await db.ChangeFeed.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).MaxAsync(x => (long?)x.Id, Ct) ?? 0;
    }

    private static async Task<List<ChangeFeedEntry>> NewRowsAsync(IdentityFixture fixture, long after)
    {
        await using var db = fixture.SystemDb();
        return await db.ChangeFeed.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).Where(x => x.Id > after).OrderBy(x => x.Id).ToListAsync(Ct);
    }

    private static async Task<long> AccessRevisionAsync(IdentityFixture fixture)
    {
        await using var db = fixture.TenantDb();
        return (await db.TenantAccessStates.SingleAsync(Ct)).Revision;
    }

    private static async Task<long> CatalogueRevisionAsync(IdentityFixture fixture)
    {
        await using var db = fixture.TenantDb();
        return (await db.TenantCatalogueStates.SingleAsync(Ct)).Revision;
    }
}
