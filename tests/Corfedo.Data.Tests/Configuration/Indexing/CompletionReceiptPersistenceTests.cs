using Corfedo.Testing.Catalog;
using Corfedo.Testing.Identity;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Fleet;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Data.Tests.Configuration.Indexing;

[Trait("Category", "Integration")]
public sealed class CompletionReceiptPersistenceTests
{
    [Fact]
    public async Task Storage_configuration_and_charge_constraints()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        await using var db = fixture.SystemDb();
        var invalid = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync("UPDATE indexing.completion_capacity SET \"ConfiguredAt\" = clock_timestamp()", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("capacity_configured", invalid.ConstraintName);
        var unattributed = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync("UPDATE indexing.completion_capacity SET \"UnattributedBytes\" = 1", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("capacity_bounds", unattributed.ConstraintName);
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE indexing.completion_capacity SET "BudgetBytes" = 1024,
              "ConfiguredAt" = clock_timestamp(), "ChargeBytes" = 42, "UnattributedBytes" = 42
            """, cancellationToken: TestContext.Current.CancellationToken);
        var capacity = await db.CompletionCapacities.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(42, capacity.UnattributedBytes); Assert.Equal(1024, capacity.BudgetBytes);
        Assert.False(db.Database.HasPendingModelChanges());
    }

    // The installation holds at most one storage claim, of a non-empty identity, a known driver and a location; an S3 claim names its
    // endpoint, a disk claim has neither endpoint nor prefix.
    [Theory]
    [InlineData(2, false, "Disk", null, "/storage", "")]
    [InlineData(1, true, "Disk", null, "/storage", "")]
    [InlineData(1, false, "Azure", null, "/storage", "")]
    [InlineData(1, false, "S3", "https://s3.example", "", "")]
    [InlineData(1, false, "S3", null, "bucket", "")]
    [InlineData(1, false, "Disk", "https://s3.example", "/storage", "")]
    [InlineData(1, false, "Disk", null, "/storage", "prefix")]
    public async Task The_storage_claim_is_a_single_row_with_an_identity_and_a_target(int id, bool empty, string driver, string? endpoint, string location, string prefix)
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        await using var db = fixture.SystemDb();
        var identity = empty ? Guid.Empty : Guid.NewGuid();
        var invalid = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlAsync($"""
            INSERT INTO system.shared_storage ("Id", "Identity", "Driver", "Endpoint", "Location", "Prefix", "ClaimedAt")
            VALUES ({id}, {identity}, {driver}, {endpoint}, {location}, {prefix}, now())
            """, TestContext.Current.CancellationToken));
        Assert.Equal("shared_storage_claim", invalid.ConstraintName);
    }

    // A fresh database holds the single capacity row with the default limits and no storage configuration.
    [Fact]
    public async Task Fresh_database_leaves_storage_unconfigured()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        await using var db = fixture.SystemDb();
        var capacity = await db.CompletionCapacities.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(capacity.ConfiguredAt); Assert.Null(capacity.MeasuredAt);
        Assert.False(await db.SharedStorageClaims.AnyAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, capacity.BudgetBytes);
        Assert.Equal(32, capacity.MaximumOutstanding); Assert.Equal(8, capacity.MaximumOutstandingPerTenant);
    }

    [Theory]
    [InlineData("\"CompletionCapacityHeld\" = FALSE", "attempt_capacity")]
    [InlineData("\"StorageChargeBytes\" = -1", "attempt_capacity")]
    [InlineData("\"StorageChargeBytes\" = 1", "attempt_capacity")]
    [InlineData("\"StorageState\" = 1", "attempt_capacity")]
    [InlineData("\"State\" = 5", "attempt_completion")]
    [InlineData("\"ValidationMissingArtifactHash\" = decode('00','hex')", "attempt_validation")]
    [InlineData("\"CompletionReceivedAt\" = clock_timestamp()", "attempt_completion")]
    public async Task Database_rejects_partial_authority_and_accounting(string mutation, string constraint)
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var id = await SeedAsync(fixture);
        await using var db = fixture.SystemDb();
        // Only fixed test cases form SQL; no user input enters this statement.
#pragma warning disable EF1002
        var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(
            $"UPDATE indexing.build_attempts SET {mutation} WHERE \"BuildId\" = {{0}}", id));
#pragma warning restore EF1002
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState); Assert.Equal(constraint, error.ConstraintName);
    }

    [Fact]
    public async Task Received_payload_and_terminal_states_require_complete_evidence()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var id = await SeedAsync(fixture);
        await using var db = fixture.SystemDb();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE indexing.build_attempts SET "State" = 5, "CompletionId" = {Guid.NewGuid()},
              "CompletionFingerprint" = {new byte[32]}, "CompletionPayload" = {new byte[] { 8, 1 }},
              "CompletionPayloadVersion" = 1, "CompletionOutcomeKind" = 4,
              "CompletionReceivedAt" = clock_timestamp()
            WHERE "BuildId" = {id}
            """, cancellationToken: TestContext.Current.CancellationToken);
        var malformed = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE indexing.build_attempts SET "CompletionPayload" = NULL WHERE "BuildId" = {id}
            """, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("attempt_completion", malformed.ConstraintName);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE indexing.build_attempts SET "State" = 2, "FailureKind" = 1, "CompletedAt" = clock_timestamp(),
              "CompletionCapacityHeld" = FALSE
            WHERE "BuildId" = {id}
            """, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, await db.Database.SqlQuery<int>($"SELECT \"State\" AS \"Value\" FROM indexing.build_attempts WHERE \"BuildId\" = {id}").SingleAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // A reservation has no upload grant. PostgreSQL must reject contradictory assigned/received states, while accepting a
    // terminal unused reservation only once it holds no charge and is reclaimed.
    [Fact]
    public async Task Reservation_constraints_preserve_unused_storage_evidence()
    {
        await using var fixture = await IdentityFixture.CreateAsync(); var id = await SeedAsync(fixture);
        await using var db = fixture.SystemDb();
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE indexing.build_attempts SET \"State\" = 7, \"AssignedAt\" = NULL WHERE \"BuildId\" = {id}", cancellationToken: TestContext.Current.CancellationToken);
        var contradictory = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE indexing.build_attempts SET \"AssignedAt\" = clock_timestamp() WHERE \"BuildId\" = {id}", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("attempt_assignment", contradictory.ConstraintName);
        var missingGrant = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE indexing.build_attempts SET \"State\" = 0 WHERE \"BuildId\" = {id}", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("attempt_assignment", missingGrant.ConstraintName);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE indexing.build_attempts SET "State" = 3, "CompletedAt" = clock_timestamp(),
              "CompletionCapacityHeld" = FALSE, "StorageChargeBytes" = 0, "StorageState" = 2 WHERE "BuildId" = {id}
            """, cancellationToken: TestContext.Current.CancellationToken);
        var attempt = await db.IndexBuildAttempts.IgnoreQueryFilters().SingleAsync(x => x.BuildId == id, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(attempt.AssignedAt); Assert.Equal(IndexAttemptState.Expired, attempt.State);
    }

    // Application writes cannot clear or change an already committed upload grant, which would otherwise allow unsafe byte credit.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Committed_assignment_time_cannot_be_removed_or_rewritten(bool remove)
    {
        await using var fixture = await IdentityFixture.CreateAsync(); var id = await SeedAsync(fixture);
        await using var db = fixture.SystemDb(); var attempt = await db.IndexBuildAttempts.IgnoreQueryFilters().SingleAsync(x => x.BuildId == id, cancellationToken: TestContext.Current.CancellationToken);
        attempt.AssignedAt = remove ? null : attempt.AssignedAt!.Value.AddSeconds(1);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        Assert.Contains("Committed assignment authority is immutable", error.Message);
    }

    private static async Task<Guid> SeedAsync(IdentityFixture fixture)
    {
        await using var db = fixture.SystemDb();
        var repository = CatalogTestData.NewRepository(fixture.Tenant, "receipt");
        var incarnation = new EngineIncarnation { NodeId = "receipt-worker", Incarnation = Guid.NewGuid(), RegistrationHash = new byte[32], RegisteredAt = DateTimeOffset.UtcNow };
        db.AddRange(repository, incarnation, new EngineNode { NodeId = incarnation.NodeId, Incarnation = incarnation.Incarnation,
            Role = EngineNodeRole.Indexer, ProtocolVersion = 2, ArtifactFormat = 1,
            MaximumBuildMemoryBytes = 1024, Slots = 1, StorageBackends = ["shared"], RegisteredAt = DateTimeOffset.UtcNow, LastHeartbeatAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        var build = new IndexBuild { BuildId = Guid.NewGuid(), TenantId = fixture.Tenant, RepositoryId = repository.RepositoryId,
            Generation = 1, ConfigurationRevision = 1, RequestIdempotencyKey = Guid.NewGuid(), RequestedBy = fixture.Actor,
            SettingsHash = new byte[32], WorkspaceInputsHash = new byte[32], PolicyHash = new byte[32], PolicyRevision = 1, ArtifactFormat = 1, PinnedCommit = new string('a', 40),
            RequestedAt = DateTimeOffset.UtcNow, CurrentAttemptNumber = 1, State = IndexBuildState.Running };
        var attempt = new IndexBuildAttempt { BuildId = build.BuildId, AttemptNumber = 1, TenantId = fixture.Tenant, RepositoryId = repository.RepositoryId,
            WorkerId = incarnation.NodeId, WorkerIncarnation = incarnation.Incarnation,
            CreatedAt = DateTimeOffset.UtcNow, AssignedAt = DateTimeOffset.UtcNow,
            State = IndexAttemptState.Running,
            CompletionCapacityHeld = true, MaximumOutputBytes = 1024, StorageChargeBytes = 1024 };
        db.AddRange(build, attempt); await db.SaveChangesAsync();
        return build.BuildId;
    }
}
