using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Runtime.Audit;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Repositories;

[Trait("Category", "Integration")]
public sealed class SavedContextTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A member manages its personal contexts and uses, but cannot manage, workspace contexts; an administrator manages both. Another
    // member's personal context does not exist for the caller.
    [Fact]
    public async Task Owners_decide_who_manages_and_who_sees_a_context()
    {
        await using var f = await AccessTestData.AdministratorAsync();
        await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register);
        var (administrator, member) = (f.Authority, f.Authority with { ActorId = f.OtherActor });
        var repository = await CatalogTestData.AddRepositoryAsync(f);
        await GrantAsync(f, f.OtherActor, repository);

        var mine = await Create(transport, member, "Backend", SavedContextOwner.Personal, repository);
        var shared = await Create(transport, administrator, "Backend", SavedContextOwner.Workspace, repository);
        Assert.Equal(FailureCode.PermissionDenied, await FailsAsync(Create(transport, member, "Shared", SavedContextOwner.Workspace)));

        var listed = (await transport.Local.InvokeAsync(new ListSavedContextsRequest(), member, Ct)).Contexts;
        Assert.Equal([(mine.ContextId, SavedContextOwner.Personal, true, (int?)0), (shared.ContextId, SavedContextOwner.Workspace, false, null)],
            listed.Select(x => (x.ContextId, x.Owner, x.Manageable, x.InaccessibleCount)));
        Assert.All(listed, x => Assert.Equal(1, x.RepositoryCount));
        // The administrator sees the workspace context but not the member's personal one.
        Assert.Equal([shared.ContextId], (await transport.Local.InvokeAsync(new ListSavedContextsRequest(), administrator, Ct)).Contexts.Select(x => x.ContextId));
        Assert.Equal(FailureCode.NotFound, await FailsAsync(transport.Local.InvokeAsync(new GetSavedContextRequest { ContextId = mine.ContextId }, administrator, Ct)));
        Assert.Equal(FailureCode.NotFound, await FailsAsync(transport.Local.InvokeAsync(
            new DeleteSavedContextRequest { ContextId = mine.ContextId, Revision = mine.Revision }, administrator, Ct)));
        Assert.Equal(FailureCode.PermissionDenied, await FailsAsync(transport.Local.InvokeAsync(
            new ChangeSavedContextRequest { ContextId = shared.ContextId, Revision = shared.Revision, Name = "Renamed" }, member, Ct)));

        var read = await transport.Local.InvokeAsync(new GetSavedContextRequest { ContextId = shared.ContextId }, member, Ct);
        var entry = Assert.Single(read.Repositories);
        Assert.Equal((repository, "github.com"), (entry.RepositoryId, entry.ForgeHost));
        await transport.Local.InvokeAsync(new DeleteSavedContextRequest { ContextId = mine.ContextId, Revision = mine.Revision }, member, Ct);
        await using var db = f.TenantDb();
        Assert.Equal([shared.ContextId], await db.SavedRepositoryContexts.Select(x => x.ContextId).ToListAsync(Ct));
    }

    // Names are unique per owner case-insensitively, a stale revision conflicts, and a change reports the new revision; renaming to another case
    // of the same name is allowed.
    [Fact]
    public async Task Duplicate_names_and_stale_revisions_conflict()
    {
        await using var f = await AccessTestData.AdministratorAsync();
        await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register);
        var (first, second) = (await CatalogTestData.AddRepositoryAsync(f, external: "first"), await CatalogTestData.AddRepositoryAsync(f, external: "second"));
        var context = await Create(transport, f.Authority, "Backend", SavedContextOwner.Personal, first);
        var other = await Create(transport, f.Authority, "Frontend", SavedContextOwner.Personal);
        var duplicate = await Assert.ThrowsAsync<OperationFailure>(() => Create(transport, f.Authority, "BACKEND", SavedContextOwner.Personal));
        Assert.Equal((FailureCode.AlreadyExists, "A context named \"BACKEND\" already exists."), (duplicate.Code, duplicate.Message));
        Assert.Equal(FailureCode.AlreadyExists, await FailsAsync(transport.Local.InvokeAsync(
            new ChangeSavedContextRequest { ContextId = other.ContextId, Revision = other.Revision, Name = "backend" }, f.Authority, Ct)));

        var changed = (await transport.Local.InvokeAsync(new ChangeSavedContextRequest
        {
            ContextId = context.ContextId, Revision = context.Revision, Name = "backend", Description = "Services", Add = [second], Remove = [first]
        }, f.Authority, Ct)).Context;
        Assert.Equal(("backend", "Services", 1), (changed.Name, changed.Description, changed.RepositoryCount));
        Assert.True(changed.Revision > context.Revision);
        Assert.True(changed.ChangedAt >= context.ChangedAt);
        Assert.Equal(FailureCode.RevisionChanged, await FailsAsync(transport.Local.InvokeAsync(
            new ChangeSavedContextRequest { ContextId = context.ContextId, Revision = context.Revision, Name = "Stale" }, f.Authority, Ct)));
        Assert.Equal(FailureCode.RevisionChanged, await FailsAsync(transport.Local.InvokeAsync(
            new DeleteSavedContextRequest { ContextId = context.ContextId, Revision = context.Revision }, f.Authority, Ct)));
        var cleared = (await transport.Local.InvokeAsync(new ChangeSavedContextRequest
            { ContextId = context.ContextId, Revision = changed.Revision, Description = "" }, f.Authority, Ct)).Context;
        Assert.Null(cleared.Description);
    }

    // "global" is reserved for context:global. A stored context with that name is still read and deleted, and a change has to rename it.
    [Fact]
    public async Task A_context_named_global_changes_only_with_a_new_name()
    {
        await using var f = await AccessTestData.AdministratorAsync();
        await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register);
        Assert.Equal(FailureCode.InvalidArgument, await FailsAsync(Create(transport, f.Authority, "Global", SavedContextOwner.Personal)));
        var stored = new SavedRepositoryContext { TenantId = f.Tenant, ActorId = f.Actor, ContextId = Guid.NewGuid(), Name = "global" };
        await using (var db = f.TenantDb())
        {
            db.SavedRepositoryContexts.Add(stored);
            await db.SaveChangesAsync(Ct);
        }
        var revision = (await transport.Local.InvokeAsync(new GetSavedContextRequest { ContextId = stored.ContextId }, f.Authority, Ct)).Context.Revision;
        var kept = await Assert.ThrowsAsync<OperationFailure>(async () => await transport.Local.InvokeAsync(
            new ChangeSavedContextRequest { ContextId = stored.ContextId, Revision = revision, Description = "Everything" }, f.Authority, Ct));
        Assert.Equal((FailureCode.InvalidArgument, "\"global\" is reserved: context:global searches every repository. Choose another name."), (kept.Code, kept.Message));
        Assert.Equal(FailureCode.InvalidArgument, await FailsAsync(transport.Local.InvokeAsync(
            new ChangeSavedContextRequest { ContextId = stored.ContextId, Revision = revision, Name = "GLOBAL" }, f.Authority, Ct)));
        var renamed = (await transport.Local.InvokeAsync(new ChangeSavedContextRequest
            { ContextId = stored.ContextId, Revision = revision, Name = "Everything", Description = "Everything" }, f.Authority, Ct)).Context;
        Assert.Equal(("Everything", "Everything"), (renamed.Name, renamed.Description));
    }

    // A member keeps at most 100 personal contexts, and a context at most 1,000 repositories.
    [Fact]
    public async Task Bounds_are_enforced()
    {
        await using var f = await AccessTestData.AdministratorAsync();
        await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register);
        await using (var db = f.TenantDb())
        {
            db.SavedRepositoryContexts.AddRange(Enumerable.Range(0, SavedContextRules.MaximumPersonal).Select(i => new SavedRepositoryContext
                { TenantId = f.Tenant, ActorId = f.Actor, ContextId = Guid.NewGuid(), Name = "Context " + i }));
            await db.SaveChangesAsync(Ct);
        }
        var full = await Assert.ThrowsAsync<OperationFailure>(() => Create(transport, f.Authority, "One more", SavedContextOwner.Personal));
        Assert.Equal((FailureCode.InvalidArgument, "A member keeps at most 100 personal contexts."), (full.Code, full.Message));
        Assert.NotNull(await Create(transport, f.Authority, "One more", SavedContextOwner.Workspace));
        Assert.Equal(FailureCode.InvalidArgument, await FailsAsync(Create(transport, f.Authority, "Large", SavedContextOwner.Workspace,
            [.. Enumerable.Range(1, SavedContextRules.MaximumRepositories + 1).Select(x => (long)x)])));
    }

    // Only a manager learns how many members it cannot read and can remove them; other members see readable repositories only. Only
    // workspace contexts are audited.
    [Fact]
    public async Task Inaccessible_members_are_counted_and_removed_only_for_managers_and_workspace_changes_are_audited()
    {
        await using var f = await AccessTestData.AdministratorAsync();
        await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register);
        var (first, second) = (await CatalogTestData.AddRepositoryAsync(f, external: "first"), await CatalogTestData.AddRepositoryAsync(f, external: "second"));
        await GrantAsync(f, f.OtherActor, first);
        var shared = await Create(transport, f.Authority, "Shared", SavedContextOwner.Workspace, first, second);
        await Create(transport, f.Authority, "Private", SavedContextOwner.Personal, first);

        var member = (await transport.Local.InvokeAsync(new GetSavedContextRequest { ContextId = shared.ContextId }, f.Authority with { ActorId = f.OtherActor }, Ct));
        Assert.Equal((1, (int?)null), (member.Context.RepositoryCount, member.Context.InaccessibleCount));
        Assert.Equal([first], member.Repositories.Select(x => x.RepositoryId));
        // An administrator whose credential selects one repository manages the context and sees the other as inaccessible.
        var narrowed = f.Authority with { Selection = new() { Repositories = new() { Mode = ResourceSelectionMode.Only, Ids = [first] } } };
        var managed = (await transport.Local.InvokeAsync(new GetSavedContextRequest { ContextId = shared.ContextId }, narrowed, Ct)).Context;
        Assert.Equal((1, (int?)1, true), (managed.RepositoryCount, managed.InaccessibleCount, managed.Manageable));
        var cleaned = (await transport.Local.InvokeAsync(new ChangeSavedContextRequest
            { ContextId = shared.ContextId, Revision = managed.Revision, RemoveInaccessible = true }, narrowed, Ct)).Context;
        Assert.Equal((1, (int?)0), (cleaned.RepositoryCount, cleaned.InaccessibleCount));
        await transport.Local.InvokeAsync(new DeleteSavedContextRequest { ContextId = shared.ContextId, Revision = cleaned.Revision }, f.Authority, Ct);

        await using var db = f.TenantDb();
        var audit = await db.AuditEvents.Where(x => x.SubjectKey == shared.ContextId.ToString("D")).OrderBy(x => x.CreatedAt).ToListAsync(Ct);
        Assert.Equal([AuditActions.SavedContextCreated.Name, AuditActions.SavedContextChanged.Name, AuditActions.SavedContextDeleted.Name],
            audit.Select(x => x.Action));
        Assert.Contains("\"repositoriesRemoved\": 1", audit[1].Detail, StringComparison.Ordinal);
        Assert.Equal(3, await db.AuditEvents.CountAsync(Ct));
    }

    private static async Task<SavedContextSummary> Create(AccessTransport transport, InvocationAuthority authority, string name, SavedContextOwner owner,
        params long[] repositories) =>
        (await transport.Local.InvokeAsync(new CreateSavedContextRequest { Name = name, Owner = owner, RepositoryIds = repositories }, authority, Ct)).Context;

    private static async Task<FailureCode> FailsAsync<T>(Task<T> call) => (await Assert.ThrowsAsync<OperationFailure>(() => call)).Code;

    private static Task<FailureCode> FailsAsync<T>(ValueTask<T> call) => FailsAsync(call.AsTask());

    private static async Task GrantAsync(IdentityFixture f, Guid actor, long repository)
    {
        await using var db = f.TenantDb();
        db.RepositoryActorGrants.Add(new() { TenantId = f.Tenant, ActorId = actor, RepositoryId = repository, Role = RepositoryRole.Reader });
        await db.SaveChangesAsync(Ct);
    }
}
