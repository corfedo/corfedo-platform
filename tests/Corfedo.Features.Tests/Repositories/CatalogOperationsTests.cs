using Corfedo.Testing.Catalog;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using System.Text.Json;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Execution;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Repositories;
using Corfedo.Features.Sources.Discovery;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;
using Corfedo.Testing.Audit;
using Microsoft.Extensions.DependencyInjection;
using Corfedo.Testing.Application.Execution;

namespace Corfedo.Features.Tests.Repositories;

[Trait("Category", "Integration")]
public sealed class CatalogOperationsTests
{
    private static async Task<long> SeedAsync(IdentityFixture identity, string external = "42", Guid? tenant = null)
    {
        var id = await CatalogTestData.AddRepositoryAsync(identity, tenant, external);
        await using var db = identity.TenantDb(tenant);
        db.RepositoryIndexConfigurations.Add(new() { TenantId = tenant ?? identity.Tenant, RepositoryId = id,
            SettingsHash = BuildInputs.Settings(new RepositoryIndexSettings()) });
        await db.SaveChangesAsync(); return id;
    }

    // Existing rows take the discovery default list with a new revision; migrate then recomputes their hashes once.
    [Fact]
    public async Task Migrate_recomputes_stale_settings_hashes()
    {
        await using var identity = await IdentityFixture.CreateAsync();
        var custom = new RepositoryIndexSettings { ExcludeOverrides = ["**/build/**", "**/bin/**"], IncludeOverrides = ["src/**"], MaxFileBytes = 4096 }.Canonicalize();
        var defaults = DiscoveryPages.DefaultSettings();
        long[] repositories = [await CatalogTestData.AddRepositoryAsync(identity, null, "42"), await CatalogTestData.AddRepositoryAsync(identity, identity.OtherTenant, "43"),
            await CatalogTestData.AddRepositoryAsync(identity, null, "44")];
        (Guid Tenant, string Ref, RepositoryIndexSettings Settings)[] rows =
            [(identity.Tenant, "refs/tags/v1", custom), (identity.OtherTenant, "HEAD", new RepositoryIndexSettings().Canonicalize()), (identity.Tenant, "HEAD", defaults)];
        for (var i = 0; i < rows.Length; i++)
        {
            await using var tenant = identity.TenantDb(rows[i].Tenant);
            tenant.RepositoryIndexConfigurations.Add(new() { TenantId = rows[i].Tenant, RepositoryId = repositories[i], RefSelector = rows[i].Ref,
                Settings = IndexConfigurationValues.Store(rows[i].Settings), SettingsHash = i == 2 ? BuildInputs.Settings(rows[i].Settings) : new byte[32] });
            await tenant.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await using var db = new CorfedoDbContext(ProductDatabaseOptions.Create(identity.Database.ConnectionString), new() { Kind = DatabaseAccessKind.Migration });
        Assert.Equal(2, await IndexConfigurationValues.RehashAsync(db, TestContext.Current.CancellationToken));
        Assert.Equal(0, await IndexConfigurationValues.RehashAsync(db, TestContext.Current.CancellationToken));
        await using var check = new CorfedoDbContext(ProductDatabaseOptions.Create(identity.Database.ConnectionString), new() { Kind = DatabaseAccessKind.Migration });
        var stored = await check.RepositoryIndexConfigurations.IgnoreQueryFilters([CorfedoQueryFilters.TenantIsolation]).AsNoTracking()
            .ToDictionaryAsync(x => x.RepositoryId, TestContext.Current.CancellationToken);
        for (var i = 0; i < rows.Length; i++)
        {
            var row = stored[repositories[i]];
            Assert.Equal(JsonSerializer.Serialize(rows[i].Settings), JsonSerializer.Serialize(IndexConfigurationValues.Read(row.Settings)));
            Assert.Equal(rows[i].Ref, row.RefSelector); Assert.Equal(1, row.Revision);
            Assert.Equal(BuildInputs.Settings(rows[i].Settings), row.SettingsHash);
        }
    }

    // The settings hash covers the index settings only: a ref selector edit keeps it, and configurations store no workspace value.
    [Fact]
    public async Task Configuration_edits_hash_the_settings_without_the_ref_selector_or_workspace_values()
    {
        await using var identity = await AccessTestData.AdministratorAsync();
        var repository = await SeedAsync(identity);
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register);
        var settings = new RepositoryIndexSettings { MaxFileBytes = 4096 };
        var changed = (await transport.LocalCatalog.InvokeAsync(new UpdateIndexConfigurationRequest { RepositoryId = repository, ExpectedRevision = 1,
            RefSelector = "HEAD", Settings = settings }, identity.Authority, TestContext.Current.CancellationToken)).Configuration;
        var moved = (await transport.LocalCatalog.InvokeAsync(new UpdateIndexConfigurationRequest { RepositoryId = repository, ExpectedRevision = 2,
            RefSelector = "refs/tags/v1", Settings = settings }, identity.Authority, TestContext.Current.CancellationToken)).Configuration;
        Assert.Equal(Convert.ToHexStringLower(BuildInputs.Settings(settings)), changed.SettingsHash);
        Assert.Equal(changed.SettingsHash, moved.SettingsHash);
        await using var db = new CorfedoDbContext(ProductDatabaseOptions.Create(identity.Database.ConnectionString), new() { Kind = DatabaseAccessKind.Migration });
        Assert.Equal(0, await IndexConfigurationValues.RehashAsync(db, TestContext.Current.CancellationToken));
        var keys = await db.Database.SqlQuery<string>($"""
            SELECT k AS "Value" FROM catalog.index_configuration, jsonb_object_keys("Settings") AS k WHERE "RepositoryId" = {repository}
            """).ToArrayAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("MaskCredentials", keys); Assert.DoesNotContain("MaxDependencyFileBytes", keys); Assert.DoesNotContain("BaseExcludes", keys);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Bounded_catalogue_and_canonical_configuration_edits_are_equivalent_locally_and_over_TLS(bool remote)
    {
        await using var identity = await AccessTestData.AdministratorAsync();
        var firstId = await SeedAsync(identity); var secondId = await SeedAsync(identity, "43");
        var foreignId = await SeedAsync(identity, tenant: identity.OtherTenant);
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register);
        var gateway = remote ? transport.RemoteCatalog : transport.LocalCatalog;
        var first = await gateway.InvokeAsync(new ListRepositoriesRequest { Limit = 1 }, identity.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(firstId, Assert.Single(first.Repositories).RepositoryId); Assert.NotNull(first.NextCursor);
        var second = await gateway.InvokeAsync(new ListRepositoriesRequest { Limit = 1, Cursor = first.NextCursor }, identity.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(secondId, Assert.Single(second.Repositories).RepositoryId); Assert.Null(second.NextCursor);
        Assert.Equal(Corfedo.Contracts.Authorization.RepositoryPermissions.ActiveAll, first.Repositories[0].Permissions);
        var current = (await gateway.InvokeAsync(new GetIndexConfigurationRequest { RepositoryId = firstId }, identity.Authority, TestContext.Current.CancellationToken)).Configuration;
        string[] patterns = ["src/**", "docs/**", "src/**"];
        var request = new UpdateIndexConfigurationRequest { RepositoryId = firstId, ExpectedRevision = current.Revision,
            RefSelector = "refs/tags/v1", Settings = current.Settings with { IncludeOverrides = patterns, MaxFileBytes = 4096, MaxPartitionBytes = 8192 } };
        var changed = (await gateway.InvokeAsync(request, identity.Authority, TestContext.Current.CancellationToken)).Configuration;
        patterns[0] = "changed/**";
        Assert.Equal(2, changed.Revision); Assert.Equal(new[] { "docs/**", "src/**" }, changed.Settings.IncludeOverrides);
        Assert.NotEqual(current.SettingsHash, changed.SettingsHash);
        Assert.Equal(JsonSerializer.Serialize(changed), JsonSerializer.Serialize((await gateway.InvokeAsync(new GetIndexConfigurationRequest { RepositoryId = firstId }, identity.Authority, TestContext.Current.CancellationToken)).Configuration));
        var conflict = await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(request, identity.Authority, TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.RevisionChanged, conflict.Code);
        var denied = await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(new GetIndexConfigurationRequest { RepositoryId = foreignId }, identity.Authority, TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.PermissionDenied, denied.Code);
        await using var check = identity.TenantDb();
        var audit = await check.AuditEvents.SingleAsync(cancellationToken: TestContext.Current.CancellationToken); Assert.Equal("repository.configuration.changed", audit.Action);
        Assert.Equal("""{"refSelector":{"from":"HEAD","to":"refs/tags/v1"},"settings":["include_overrides","max_file_bytes","max_partition_bytes"]}""",
            AuditJson.Canonical(audit.Detail));
        Assert.Equal(identity.Actor, audit.ActorId); Assert.Equal(firstId.ToString(System.Globalization.CultureInfo.InvariantCulture), audit.SubjectKey);
        Assert.Equal(0, (await check.Repositories.SingleAsync(x => x.RepositoryId == firstId, cancellationToken: TestContext.Current.CancellationToken)).DesiredGeneration);
    }

    [Fact]
    public async Task Read_grants_do_not_allow_configuration_changes_and_deletion_fences_hide_the_resource()
    {
        await using var identity = await IdentityFixture.CreateAsync(); var repository = await SeedAsync(identity);
        await using (var db = identity.TenantDb())
        {
            db.RepositoryActorGrants.Add(new() { TenantId = identity.Tenant, ActorId = identity.Actor, RepositoryId = repository });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register); var gateway = transport.LocalCatalog;
        var current = (await gateway.InvokeAsync(new GetIndexConfigurationRequest { RepositoryId = repository }, identity.Authority, TestContext.Current.CancellationToken)).Configuration;
        var denied = await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(new UpdateIndexConfigurationRequest()
            { RepositoryId = repository, ExpectedRevision = current.Revision, RefSelector = "HEAD", Settings = current.Settings }, identity.Authority, TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.PermissionDenied, denied.Code);
        await using (var db = identity.TenantDb())
        {
            Assert.Empty(await db.AuditEvents.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)); (await db.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Lifecycle = RepositoryLifecycle.Deleting; await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        Assert.Empty((await gateway.InvokeAsync(new ListRepositoriesRequest(), identity.Authority, TestContext.Current.CancellationToken)).Repositories);
        await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(new GetIndexConfigurationRequest { RepositoryId = repository }, identity.Authority, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Racing_configuration_edits_have_one_commit_and_one_conflict()
    {
        await using var identity = await AccessTestData.AdministratorAsync(); var repository = await SeedAsync(identity);
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register); var gateway = transport.LocalCatalog;
        async Task<string> Edit(string reference)
        {
            try { await gateway.InvokeAsync(new UpdateIndexConfigurationRequest { RepositoryId = repository, ExpectedRevision = 1,
                RefSelector = reference, Settings = new() }, identity.Authority); return "committed"; }
            catch (OperationFailure error) { return error.Code.PublicName(); }
        }
        var outcomes = await Task.WhenAll(Edit("refs/heads/a"), Edit("refs/heads/b"));
        Assert.Equal(new[] { "committed", "revision_changed" }, outcomes.Order(StringComparer.Ordinal));
        await using var db = identity.TenantDb(); Assert.Equal(2, (await db.RepositoryIndexConfigurations.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision);
        Assert.Single(await db.AuditEvents.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Configuration_and_required_audit_rollback_together_before_commit()
    {
        await using var identity = await AccessTestData.AdministratorAsync(); var repository = await SeedAsync(identity);
        var failure = new RollbackAfterSave(async (db, ct) =>
        {
            Assert.Equal(2, (await db.RepositoryIndexConfigurations.SingleAsync(ct)).Revision);
            Assert.Single(await db.AuditEvents.ToArrayAsync(ct));
        });
        using var host = await AccessTestHost.BuildAsync(identity.Database, TestOperations.Gateway, failure, connection: identity.Database.ConnectionString);
        var destination = host.Services.GetRequiredService<OperationInvoker>();
        await InvocationFailures.InternalAsync<InjectedCommitFailure>(async () => await destination.InvokeAsync(new UpdateIndexConfigurationRequest
            { RepositoryId = repository, ExpectedRevision = 1, RefSelector = "refs/heads/new", Settings = new() }, new TrustedInvocation(AccessTransport.TestSender(), identity.Authority), TestContext.Current.CancellationToken));
        Assert.True(failure.Observed);
        await using var check = identity.TenantDb(); var configuration = await check.RepositoryIndexConfigurations.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, configuration.Revision); Assert.Equal("HEAD", configuration.RefSelector); Assert.Empty(await check.AuditEvents.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Invalid_limits_references_and_settings_fail_before_mutation()
    {
        await using var identity = await AccessTestData.AdministratorAsync(); var repository = await SeedAsync(identity);
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register); var gateway = transport.LocalCatalog;
        foreach (var input in new[] { new ListRepositoriesRequest { Limit = 0 }, new() { Limit = 101 }, new() { Cursor = "" }, new() { Cursor = repository.ToString(System.Globalization.CultureInfo.InvariantCulture) } })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(input, identity.Authority, TestContext.Current.CancellationToken))).Code);
        var valid = new UpdateIndexConfigurationRequest { RepositoryId = repository, ExpectedRevision = 1, RefSelector = "HEAD", Settings = new() };
        foreach (var invalid in new[] { valid with { RepositoryId = 0 }, valid with { ExpectedRevision = 0 }, valid with { RefSelector = "refs/heads/../private" },
            valid with { RefSelector = "refs/tags/.hidden" }, valid with { Settings = new() { ExcludeOverrides = ["../outside"] } },
            valid with { Settings = new() { MaxFileBytes = 9000, MaxPartitionBytes = 8000 } },
            valid with { Settings = new() { ExcludeOverrides = Enumerable.Repeat("file", 65).ToArray() } } })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(invalid, identity.Authority, TestContext.Current.CancellationToken))).Code);
        await using var check = identity.TenantDb(); Assert.Empty(await check.AuditEvents.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }
}
