using Corfedo.Testing.Identity;
using System.Security.Cryptography;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Data.Tests.Configuration.Catalog;

[Trait("Category", "Integration")]
public sealed class SearchHistoryPersistenceTests
{
    // History has both tenant and actor isolation; typed JSON round-trips omitted/empty selections and keeps only identities after referenced catalogue items disappear.
    [Fact]
    public async Task Private_history_filters_and_typed_scope_round_trip()
    {
        await using var f = await IdentityFixture.CreateAsync(); var entry = Entry(f.Tenant, f.Actor);
        entry.Scope = new() { RepositoryIds = [], ContextIds = [Guid.NewGuid()], ExcludedRepositoryIds = [42], DirectoryRepositoryId = 99, DirectoryPrefix = "src/core" };
        await using (var system = f.SystemDb())
        {
            system.SearchHistoryEntries.AddRange(entry, Entry(f.Tenant, f.OtherActor), Entry(f.OtherTenant, f.Actor));
            await system.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await using var db = f.TenantDb(); var read = await db.SearchHistoryEntries.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(entry.EntryId, read.EntryId); Assert.Empty(read.Scope.RepositoryIds!);
        Assert.Equal(entry.Scope.ContextIds, read.Scope.ContextIds); Assert.Equal([42L], read.Scope.ExcludedRepositoryIds);
        Assert.Equal(99L, read.Scope.DirectoryRepositoryId); Assert.Equal("src/core", read.Scope.DirectoryPrefix);
        await using var other = f.TenantDb(f.OtherTenant); Assert.Null((await other.SearchHistoryEntries.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Scope.RepositoryIds);
        await using var unbound = f.SystemDb(); Assert.Empty(await unbound.SearchHistoryEntries.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // Tenant writes cannot impersonate another actor, even one that is a member of the workspace.
    [Fact]
    public async Task History_writes_belong_to_the_current_actor()
    {
        await using var f = await IdentityFixture.CreateAsync(); await using var db = f.TenantDb();
        db.Memberships.Add(new() { TenantId = f.Tenant, ActorId = f.OtherActor }); await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        db.SearchHistoryEntries.Add(Entry(f.Tenant, f.OtherActor));
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
    }

    // History does not depend on the membership row: deleting the membership leaves the actor's entries in that workspace for retention.
    [Fact]
    public async Task Membership_deletion_leaves_history()
    {
        await using var f = await IdentityFixture.CreateAsync();
        await using (var db = f.SystemDb()) { db.SearchHistoryEntries.AddRange(Entry(f.Tenant, f.Actor), Entry(f.OtherTenant, f.Actor)); await db.SaveChangesAsync(TestContext.Current.CancellationToken); }
        await using var other = f.TenantDb(f.OtherTenant);
        Assert.Equal(1, await other.Memberships.Where(x => x.ActorId == f.Actor).ExecuteDeleteAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(await other.SearchHistoryEntries.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        await using var tenant = f.TenantDb(); Assert.Single(await tenant.SearchHistoryEntries.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // The preference is the actor's in every workspace: a tenant scope creates and changes only its own actor's row, reads only it, and
    // another workspace of the same actor sees the same row.
    [Fact]
    public async Task Preference_is_private_to_the_actor_and_shared_across_workspaces()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await IdentityFixture.CreateAsync();
        await using (var system = f.SystemDb())
        { system.SearchHistoryPreferences.Add(new() { ActorId = f.OtherActor, KeepSearchHistory = true }); await system.SaveChangesAsync(ct); }
        var clearedAt = DateTimeOffset.UtcNow;
        await using (var db = f.TenantDb())
        {
            Assert.Empty(await db.SearchHistoryPreferences.ToArrayAsync(ct));
            db.SearchHistoryPreferences.Add(new() { ActorId = f.Actor, KeepSearchHistory = false, SearchHistoryClearedAt = clearedAt });
            await db.SaveChangesAsync(ct);
        }
        await using (var other = f.TenantDb(f.OtherTenant))
        {
            var read = Assert.Single(await other.SearchHistoryPreferences.ToArrayAsync(ct));
            Assert.Equal(f.Actor, read.ActorId); Assert.False(read.KeepSearchHistory);
            Assert.Equal(clearedAt.ToUnixTimeMilliseconds(), read.SearchHistoryClearedAt!.Value.ToUnixTimeMilliseconds());
            read.KeepSearchHistory = true; await other.SaveChangesAsync(ct);
        }
        await using (var db = f.TenantDb())
        {
            var read = await db.SearchHistoryPreferences.SingleAsync(ct);
            Assert.True(read.KeepSearchHistory); Assert.NotNull(read.SearchHistoryClearedAt);
            db.SearchHistoryPreferences.Add(new() { ActorId = f.OtherActor, KeepSearchHistory = false });
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(ct));
            db.ChangeTracker.Clear();
            var foreign = await db.SearchHistoryPreferences.IgnoreQueryFilters([CorfedoQueryFilters.ActorPrivacy]).SingleAsync(x => x.ActorId == f.OtherActor, ct);
            foreign.KeepSearchHistory = false;
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(ct));
            db.ChangeTracker.Clear();
            db.SearchHistoryPreferences.Remove(await db.SearchHistoryPreferences.SingleAsync(ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(ct));
        }
        await using var unbound = f.SystemDb();
        Assert.Empty(await unbound.SearchHistoryPreferences.ToArrayAsync(ct));
        Assert.Equal(2, await unbound.SearchHistoryPreferences.IgnoreQueryFilters([CorfedoQueryFilters.ActorPrivacy]).CountAsync(ct));
        Assert.True(await unbound.SearchHistoryPreferences.IgnoreQueryFilters([CorfedoQueryFilters.ActorPrivacy]).AnyAsync(x => x.ActorId == f.OtherActor && x.KeepSearchHistory, ct));
    }

    // The option checks admit case No/Yes and result types File through Symbol only.
    [Fact]
    public async Task Option_checks_admit_known_case_modes_and_result_types_only()
    {
        await using var f = await IdentityFixture.CreateAsync(); await using var db = f.SystemDb();
        var entry = Entry(f.Tenant, f.Actor); entry.CaseMode = SearchHistoryCaseMode.Yes; entry.ResultType = SearchHistoryResultType.Symbol;
        db.SearchHistoryEntries.Add(entry); await db.SaveChangesAsync(TestContext.Current.CancellationToken); db.ChangeTracker.Clear();
        foreach (var invalid in new Action<SearchHistoryEntry>[] { x => x.CaseMode = (SearchHistoryCaseMode)2, x => x.ResultType = (SearchHistoryResultType)5 })
        {
            var rejected = Entry(f.Tenant, f.Actor); invalid(rejected);
            db.SearchHistoryEntries.Add(rejected);
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
            Assert.Equal(PostgresErrorCodes.CheckViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
            db.ChangeTracker.Clear();
        }
        Assert.False(db.Database.HasPendingModelChanges());
    }

    private static SearchHistoryEntry Entry(Guid tenant, Guid actor) => new()
    { EntryId = Guid.NewGuid(), TenantId = tenant, ActorId = actor, Query = "needle", CanonicalHash = RandomNumberGenerator.GetBytes(32), LastSubmittedAt = DateTimeOffset.UtcNow };
}
