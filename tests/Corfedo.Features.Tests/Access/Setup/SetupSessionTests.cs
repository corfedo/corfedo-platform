using Corfedo.Contracts.Access;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Execution;
using Corfedo.Features.Access.Setup;
using Corfedo.Features.Access.Setup.Recovery;
using Corfedo.Runtime.Audit;
using Corfedo.Identity.Setup;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Features.Tests.Access.Setup;

/// <summary>Setup and recovery sessions as Web keeps them on the authentication connection, and who may write recovery capabilities.</summary>
[Trait("Category", "Integration")]
public sealed class SetupSessionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_hand_off_moves_the_session_to_its_workspace_once_and_setup_starts_only_before_completion()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        await using (var db = fixture.SystemDb())
        {
            (await db.Installations.IgnoreQueryFilters().SingleAsync(Ct)).SetupCompletedAt = null;
            await db.SaveChangesAsync(Ct);
        }
        var store = new SetupSessionStore(ProductDatabaseOptions.Create(await fixture.Database.CreateAuthenticationConnectionAsync()), TimeProvider.System);
        // The installation already stores its setup workspace, so every session continues in it.
        var grant = (await store.StartSetupAsync(Ct))!;
        Assert.Equal((AccessSetupPurpose.Setup, fixture.Tenant, true), (grant.Credential.Purpose, grant.Credential.WorkspaceId, grant.Credential.WorkspaceExists));
        var code = (await store.CreateHandOffAsync(grant.Credential.SessionId, Ct))!;
        Assert.Null(await store.ConsumeHandOffAsync(code, fixture.OtherTenant, Ct));
        var moved = (await store.ConsumeHandOffAsync(code, fixture.Tenant, Ct))!;
        // The session keeps its expiry, at the stored timestamp's precision.
        Assert.Equal(grant.Credential.ExpiresAt, moved.Credential.ExpiresAt, TimeSpan.FromMilliseconds(1));
        Assert.Null(await store.ConsumeHandOffAsync(code, fixture.Tenant, Ct));
        // The hand-off rotates the cookie's token.
        Assert.Null(await store.AuthenticateAsync(grant.CookieValue, Ct));
        Assert.Equal(grant.Credential.SessionId, (await store.AuthenticateAsync(moved.CookieValue, Ct))!.SessionId);
        Assert.Null(await store.AuthenticateAsync(moved.CookieValue[..^2] + "AA", Ct));

        await using (var db = fixture.SystemDb())
        {
            (await db.Installations.IgnoreQueryFilters().SingleAsync(Ct)).SetupCompletedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(Ct);
        }
        Assert.Null(await store.StartSetupAsync(Ct));
        Assert.Null(await store.AuthenticateAsync(moved.CookieValue, Ct));
    }

    [Fact]
    public async Task An_operator_command_names_its_workspace_by_address_or_takes_the_only_one()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        await using var db = new CorfedoDbContext(ProductDatabaseOptions.Create(database.ConnectionString), new() { Kind = DatabaseAccessKind.System });
        Task<OperatorWorkspace> ResolveAsync(string? slug) => new ResolveOperatorWorkspaceHandler(db).Handle(new() { Slug = slug }, Ct).AsTask();
        async Task<Corfedo.Contracts.Execution.FailureCode> FailureAsync(string? slug) =>
            (await Assert.ThrowsAsync<Corfedo.Contracts.Execution.OperationFailure>(() => ResolveAsync(slug))).Code;
        Assert.Equal(Corfedo.Contracts.Execution.FailureCode.NotFound, await FailureAsync(null));
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        db.Tenants.Add(new Tenant { TenantId = first, Name = "A", Slug = "tenant-a" });
        await db.SaveChangesAsync(Ct);
        Assert.Equal(new OperatorWorkspace { TenantId = first, Slug = "tenant-a" }, await ResolveAsync(null));
        Assert.Equal(new OperatorWorkspace { TenantId = first, Slug = "tenant-a" }, await ResolveAsync("Tenant-A"));
        db.Tenants.Add(new Tenant { TenantId = second, Name = "B", Slug = "tenant-b" });
        await db.SaveChangesAsync(Ct);
        Assert.Equal(Corfedo.Contracts.Execution.FailureCode.InvalidArgument, await FailureAsync(null));
        Assert.Equal(second, (await ResolveAsync("tenant-b")).TenantId);
        Assert.Equal(Corfedo.Contracts.Execution.FailureCode.NotFound, await FailureAsync("missing"));
    }

    [Fact]
    public async Task A_recovery_capability_works_once_for_its_workspace_and_only_the_deployment_role_writes_capabilities()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        // The command looks the workspace up across workspaces (ResolveOperatorWorkspace), then issues in a context bound to it.
        CorfedoDbContext Bound(string connection, Guid tenant) =>
            new(ProductDatabaseOptions.Create(connection), new() { Kind = DatabaseAccessKind.System, TenantId = tenant });
        Task<IssuedRecovery> IssueAsync(CorfedoDbContext db, Guid tenant, string slug) =>
            new IssueRecoveryHandler(db, new AuditLog(TimeProvider.System), TimeProvider.System).Handle(new() { TenantId = tenant, Slug = slug }, Ct).AsTask();
        async Task<Corfedo.Contracts.Execution.FailureCode> FailureAsync(Func<Task> action) =>
            (await Assert.ThrowsAsync<Corfedo.Contracts.Execution.OperationFailure>(action)).Code;
        // Recovery is for set-up installations; before completion the setup secret is the way in.
        await using (var deployment = fixture.SystemDb())
        {
            var installation = await deployment.Installations.SingleAsync(Ct);
            installation.SetupCompletedAt = null;
            await deployment.SaveChangesAsync(Ct);
            await using (var bound = Bound(fixture.Database.ConnectionString, fixture.Tenant))
                Assert.Equal(Corfedo.Contracts.Execution.FailureCode.Conflict, await FailureAsync(() => IssueAsync(bound, fixture.Tenant, "tenant-a")));
            installation.SetupCompletedAt = DateTimeOffset.UtcNow;
            await deployment.SaveChangesAsync(Ct);
        }
        // A workspace that is no longer at the looked-up address, here another workspace's, is not found.
        await using (var other = Bound(fixture.Database.ConnectionString, fixture.OtherTenant))
            Assert.Equal(Corfedo.Contracts.Execution.FailureCode.NotFound, await FailureAsync(() => IssueAsync(other, fixture.OtherTenant, "tenant-a")));
        IssuedRecovery issued;
        await using (var deployment = Bound(fixture.Database.ConnectionString, fixture.Tenant))
            issued = await IssueAsync(deployment, fixture.Tenant, "tenant-a");
        var authentication = await fixture.Database.CreateAuthenticationConnectionAsync();
        var runtime = await fixture.Database.CreateRuntimeConnectionAsync();
        await using (var serving = Bound(runtime, fixture.Tenant))
        {
            // The database denies the runtime role capability writes.
            var refused = await Assert.ThrowsAnyAsync<Exception>(() => IssueAsync(serving, fixture.Tenant, "tenant-a"));
            Assert.True((refused as Npgsql.PostgresException ?? refused.InnerException as Npgsql.PostgresException)?.SqlState
                == Npgsql.PostgresErrorCodes.InsufficientPrivilege, refused.ToString());
        }

        var store = new SetupSessionStore(ProductDatabaseOptions.Create(authentication), TimeProvider.System);
        Assert.Null(await store.StartRecoveryAsync(issued.Token, fixture.OtherTenant, Ct));
        var grant = (await store.StartRecoveryAsync(issued.Token, fixture.Tenant, Ct))!;
        // The session expires with the capability, at the stored timestamp's precision.
        Assert.Equal((AccessSetupPurpose.Recovery, fixture.Tenant), (grant.Credential.Purpose, grant.Credential.WorkspaceId));
        Assert.Equal(issued.ExpiresAt, grant.Credential.ExpiresAt, TimeSpan.FromMilliseconds(1));
        Assert.Null(await store.StartRecoveryAsync(issued.Token, fixture.Tenant, Ct));

        var id = Guid.ParseExact(issued.Token[..32], "N");
        foreach (var (connection, statement) in new[]
        {
            (runtime, """INSERT INTO system.recovery_capabilities ("CapabilityId", "TenantId", "TokenHash", "CreatedAt", "ExpiresAt") VALUES (gen_random_uuid(), @tenant, '\x00', now(), now() + interval '1 hour')"""),
            (runtime, """UPDATE system.recovery_capabilities SET "ConsumedAt" = NULL WHERE "CapabilityId" = @id"""),
            (runtime, """DELETE FROM system.recovery_capabilities WHERE "CapabilityId" = @id"""),
            (authentication, """INSERT INTO system.recovery_capabilities ("CapabilityId", "TenantId", "TokenHash", "CreatedAt", "ExpiresAt") VALUES (gen_random_uuid(), @tenant, '\x00', now(), now() + interval '1 hour')"""),
            (authentication, """UPDATE system.recovery_capabilities SET "ExpiresAt" = now() + interval '1 day' WHERE "CapabilityId" = @id"""),
            (authentication, """UPDATE system.recovery_capabilities SET "TokenHash" = '\x00' WHERE "CapabilityId" = @id"""),
            (authentication, """DELETE FROM system.recovery_capabilities WHERE "CapabilityId" = @id"""),
        })
        {
            var failure = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, statement, id, fixture.Tenant));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, failure.SqlState);
        }
        // Serving roles read capabilities, and Web marks them consumed.
        Assert.Equal(1, await ExecuteAsync(authentication, """UPDATE system.recovery_capabilities SET "ConsumedAt" = now() WHERE "CapabilityId" = @id""", id, fixture.Tenant));
        Assert.Equal(1, await ExecuteAsync(runtime, """SELECT 1 FROM system.recovery_capabilities WHERE "CapabilityId" = @id""", id, fixture.Tenant, scalar: true));
    }

    private static async Task<int> ExecuteAsync(string connectionString, string statement, Guid id, Guid tenant, bool scalar = false)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(statement, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("tenant", tenant);
        return scalar ? Convert.ToInt32(await command.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture) : await command.ExecuteNonQueryAsync(Ct);
    }
}
