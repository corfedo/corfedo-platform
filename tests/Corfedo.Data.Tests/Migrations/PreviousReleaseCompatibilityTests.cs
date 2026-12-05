using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Execution;
using Corfedo.Testing.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Corfedo.Data.Tests.Migrations;

/// <summary>
/// A database migrated to this release keeps the previous release's processes working: its tables, columns and privileges. The rule tests build
/// previous releases from the current snapshot.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PreviousReleaseCompatibilityTests(PreviousReleaseCompatibilityTests.HeadDatabase head) : IClassFixture<PreviousReleaseCompatibilityTests.HeadDatabase>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A database at the head migration with its columns and objects, and the current snapshot.</summary>
    public sealed class HeadDatabase : IAsyncLifetime
    {
        public string[] Snapshot { get; } = File.ReadAllText(ReleaseCompatibility.RepositoryFile("contracts", "snapshot.txt")).Split('\n');
        internal PostgresDatabase Database { get; private set; } = null!;
        internal IReadOnlyDictionary<string, IReadOnlyDictionary<string, CatalogColumn>> Columns { get; private set; } = null!;
        internal IReadOnlySet<string> Objects { get; private set; } = null!;

        public async ValueTask InitializeAsync()
        {
            Database = await PostgresDatabase.CreateAsync();
            Columns = await ReleaseCompatibility.ReadColumnsAsync(Database.ConnectionString, CancellationToken.None);
            Objects = await ReleaseCompatibility.ReadObjectsAsync(Database.ConnectionString, CancellationToken.None);
        }

        public async ValueTask DisposeAsync()
        {
            if (Database is not null) await Database.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_migrated_database_keeps_the_tables_columns_and_grants_of_the_previous_release()
    {
        // Without a declared release to run beside, an update stops the running release first, so no previous release shares the database.
        if (PreviousRelease() is not { } previous) return;
        await using var database = await PostgresDatabase.CreateEmptyAsync();
        IReadOnlySet<string> objects;
        await using (var db = Context(database.ConnectionString))
        {
            Assert.Contains(previous.Migration, db.Database.GetMigrations());
            var migrator = db.GetService<IMigrator>();
            // The previous release uses only the objects of its head migration.
            await migrator.MigrateAsync(previous.Migration, Ct);
            objects = await ReleaseCompatibility.ReadObjectsAsync(database.ConnectionString, Ct);
            await migrator.MigrateAsync(cancellationToken: Ct);
        }

        List<string> findings =
        [
            .. ReleaseCompatibility.SchemaFindings(previous, await ReleaseCompatibility.ReadColumnsAsync(database.ConnectionString, Ct)),
            .. await ReleaseCompatibility.GrantFindingsAsync(database, previous, objects, Ct)
        ];
        Assert.True(findings.Count == 0, "The previous release cannot run on the migrated database:\n" + string.Join('\n', findings));
    }

    [Fact]
    public async Task The_current_snapshot_matches_the_database_and_grants_it_describes()
    {
        var current = DatabaseSections.Parse(string.Join('\n', head.Snapshot));
        Assert.NotEmpty(current.Tables);
        Assert.NotEmpty(current.GrantSets);
        Assert.Empty(ReleaseCompatibility.SchemaFindings(current, head.Columns));
        Assert.Empty(await ReleaseCompatibility.GrantFindingsAsync(head.Database, current, head.Objects, Ct));
    }

    [Fact]
    public void A_mapped_table_or_column_that_does_not_exist_is_a_finding()
    {
        var (line, column) = FirstColumn(_ => true);
        var table = column[..column.LastIndexOf('.')];
        var previous = Previous(head.Snapshot[..line]
            .Append("  column Missing uuid")
            .Concat(head.Snapshot[line..].SelectMany(x => x == "[grants]" ? ["table ai.missing", "  column Id uuid required", x] : new[] { x })));

        Assert.Equal([$"column {table}.Missing does not exist", "table ai.missing does not exist"],
            ReleaseCompatibility.SchemaFindings(previous, head.Columns).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_mapped_column_of_another_type_is_a_finding()
    {
        var (line, column) = FirstColumn(x => x.EndsWith(" integer required", StringComparison.Ordinal));
        var previous = Previous(head.Snapshot.Select((x, i) => i == line ? x.Replace(" integer required", " bigint required", StringComparison.Ordinal) : x));

        Assert.Equal([$"column {column} is integer, the previous release maps bigint"], ReleaseCompatibility.SchemaFindings(previous, head.Columns));
    }

    [Fact]
    public void A_column_mapped_as_nullable_that_is_not_null_is_a_finding()
    {
        var (line, column) = FirstColumn(x => x.EndsWith(" uuid required", StringComparison.Ordinal));
        var previous = Previous(head.Snapshot.Select((x, i) => i == line ? x[..^" required".Length] : x));

        Assert.Equal([$"column {column} is NOT NULL, the previous release maps it as nullable"], ReleaseCompatibility.SchemaFindings(previous, head.Columns));
    }

    [Fact]
    public void A_column_mapped_with_a_default_that_has_none_is_a_finding()
    {
        var (line, column) = FirstColumn(x => x.EndsWith(" uuid required", StringComparison.Ordinal));
        var previous = Previous(head.Snapshot.Select((x, i) => i == line ? x + " default gen_random_uuid()" : x));

        Assert.Equal([$"column {column} has no default, and the previous release's inserts rely on one"],
            ReleaseCompatibility.SchemaFindings(previous, head.Columns));
    }

    [Theory]
    [InlineData(" STORED", "", "a generated column, and the previous release's inserts and updates write it")]
    [InlineData(" default GENERATED ALWAYS AS IDENTITY", "", "an identity column GENERATED ALWAYS, and the previous release's inserts and updates write it")]
    [InlineData(" default GENERATED ALWAYS AS IDENTITY", " default 0", "an identity column GENERATED ALWAYS, and the previous release's inserts and updates write it")]
    [InlineData(" default GENERATED ALWAYS AS IDENTITY", " default GENERATED BY DEFAULT AS IDENTITY",
        "an identity column GENERATED ALWAYS, and the previous release's inserts and updates write it")]
    [InlineData(" STORED", " default GENERATED ALWAYS AS IDENTITY", "a generated column, the previous release maps an identity column GENERATED ALWAYS")]
    public void A_mapped_column_the_database_generates_of_another_kind_than_recorded_is_a_finding(string generated, string recorded, string finding)
    {
        var (line, column) = FirstColumn(x => x.EndsWith(generated, StringComparison.Ordinal));
        var previous = Previous(head.Snapshot.Select((x, i) => i == line ? x[..x.IndexOf(" default ", StringComparison.Ordinal)] + recorded : x));

        Assert.Equal([$"column {column} is {finding}"], ReleaseCompatibility.SchemaFindings(previous, head.Columns));
    }

    [Theory]
    [InlineData(" default GENERATED ALWAYS AS IDENTITY", nameof(GeneratedValue.IdentityAlways))]
    [InlineData(" STORED", nameof(GeneratedValue.Computed))]
    public void A_mapped_column_the_database_generates_as_recorded_is_not_a_finding(string generated, string kind)
    {
        var (_, column) = FirstColumn(x => x.EndsWith(generated, StringComparison.Ordinal));
        var previous = Previous(head.Snapshot);
        var at = column.LastIndexOf('.');

        Assert.Equal(kind, previous.Tables[column[..at]][column[(at + 1)..]].Generated.ToString());
        Assert.Equal(kind, head.Columns[column[..at]][column[(at + 1)..]].Generated.ToString());
        Assert.DoesNotContain(ReleaseCompatibility.SchemaFindings(previous, head.Columns), x => x.StartsWith($"column {column} ", StringComparison.Ordinal));
    }

    [Fact]
    public void An_unmapped_not_null_column_without_a_default_is_a_finding()
    {
        var (line, column) = FirstColumn(x => x.EndsWith(" uuid required", StringComparison.Ordinal));
        var previous = Previous(head.Snapshot.Where((_, i) => i != line));

        Assert.Equal([$"column {column} is NOT NULL without a default, and the previous release's inserts omit it"],
            ReleaseCompatibility.SchemaFindings(previous, head.Columns));
    }

    [Fact]
    public void Unmapped_nullable_or_defaulted_columns_are_not_findings()
    {
        // Defaults include default SQL and values, identity columns and generated columns.
        static bool Omittable(string line) => line.StartsWith("  column ", StringComparison.Ordinal)
            && (line.Contains(" default ", StringComparison.Ordinal) || !line.EndsWith(" required", StringComparison.Ordinal));
        Assert.Contains(head.Snapshot, x => Omittable(x) && x.EndsWith(" default GENERATED ALWAYS AS IDENTITY", StringComparison.Ordinal));
        Assert.Contains(head.Snapshot, x => Omittable(x) && x.EndsWith(" STORED", StringComparison.Ordinal));

        var schema = Array.IndexOf(head.Snapshot, "[schema]");
        var grants = Array.IndexOf(head.Snapshot, "[grants]");
        var previous = Previous(head.Snapshot.Where((x, i) => i < schema || i > grants || !Omittable(x)));

        Assert.Empty(ReleaseCompatibility.SchemaFindings(previous, head.Columns));
    }

    [Fact]
    public async Task A_privilege_or_grant_set_the_current_release_lacks_is_a_finding()
    {
        var previous = Previous(head.Snapshot.SelectMany(x => x == "set Webhooks"
            ? [x, "  GRANT TRUNCATE ON system.change_feed TO \"runtime_role\";", "  GRANT SELECT ON system.retired TO \"runtime_role\";"]
            : x == "[jobs]" ? ["set Retired", "  GRANT USAGE ON SCHEMA system TO \"runtime_role\";", x] : new[] { x }));

        Assert.Collection(await ReleaseCompatibility.GrantFindingsAsync(head.Database, previous, head.Objects, Ct),
            x => Assert.StartsWith("grant set Webhooks: GRANT SELECT ON system.retired TO \"runtime_role\"; fails: relation \"system.retired\" does not exist", x),
            x => Assert.Equal("grant set Webhooks does not give table system.change_feed TRUNCATE", x),
            x => Assert.Equal("grant set Retired does not exist", x));
    }

    [Fact]
    public async Task Privileges_on_a_table_absent_at_the_previous_head_migration_are_not_findings()
    {
        // The previous release's statements on all tables of the schema also cover this table, to which the current grant set gives no access.
        const string revoke = "  REVOKE ALL ON system.data_protection_keys, system.browser_tickets FROM \"runtime_role\";";
        Assert.Contains(revoke, head.Snapshot);
        var previous = Previous(head.Snapshot.Select(x => x == revoke ? "  REVOKE ALL ON system.browser_tickets FROM \"runtime_role\";" : x));
        static bool Added(string x) => x == "table system.data_protection_keys" || x.StartsWith("column system.data_protection_keys.", StringComparison.Ordinal);

        var compared = await ReleaseCompatibility.GrantFindingsAsync(head.Database, previous, head.Objects, Ct);
        Assert.NotEmpty(compared);
        Assert.All(compared, x => Assert.Contains(" system.data_protection_keys", x, StringComparison.Ordinal));
        Assert.Empty(await ReleaseCompatibility.GrantFindingsAsync(head.Database, previous, head.Objects.Where(x => !Added(x)).ToHashSet(StringComparer.Ordinal), Ct));
    }

    private static DatabaseSections? PreviousRelease()
    {
        var path = ReleaseCompatibility.RepositoryFile("contracts", "previous-release.txt");
        return File.Exists(path) ? DatabaseSections.Parse(File.ReadAllText(path)) : null;
    }

    private static CorfedoDbContext Context(string connection) =>
        new(ProductDatabaseOptions.Create(connection), new() { Kind = DatabaseAccessKind.Migration });

    private static DatabaseSections Previous(IEnumerable<string> lines) => DatabaseSections.Parse(string.Join('\n', lines));

    /// <summary>The first column line of the snapshot's <c>[schema]</c> section that <paramref name="match"/> accepts, and its <c>schema.table.column</c>.</summary>
    private (int Line, string Column) FirstColumn(Func<string, bool> match)
    {
        string? table = null;
        for (var i = Array.IndexOf(head.Snapshot, "[schema]") + 1; head.Snapshot[i] != "[grants]"; i++)
        {
            if (head.Snapshot[i].StartsWith("table ", StringComparison.Ordinal)) table = head.Snapshot[i]["table ".Length..];
            else if (head.Snapshot[i].StartsWith("  column ", StringComparison.Ordinal) && match(head.Snapshot[i]))
                return (i, $"{table}.{head.Snapshot[i].Split(' ')[3]}");
        }

        throw new InvalidOperationException("No column of the snapshot matches.");
    }
}
