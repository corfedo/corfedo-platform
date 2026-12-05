using Corfedo.Runtime.Persistence;
using Corfedo.Testing.Postgres;
using Npgsql;

namespace Corfedo.Data.Tests.Migrations;

/// <summary>A column whose value the database generates and whose writes fail: a computed column, or an identity column <c>GENERATED ALWAYS</c>.</summary>
internal enum GeneratedValue { None, Computed, IdentityAlways }

/// <summary>
/// A column as a release's EF model maps it: its store type, whether it is required, whether it has a database default and whether that default is
/// a computed or <c>GENERATED ALWAYS</c> identity value.
/// </summary>
internal sealed record SnapshotColumn(string Type, bool Required, bool HasDefault, GeneratedValue Generated);

/// <summary>
/// A column of the database: its type as <c>format_type</c> writes it, whether an insert may omit it without failing, and whether it is a computed
/// or <c>GENERATED ALWAYS</c> identity column.
/// </summary>
internal sealed record CatalogColumn(string Type, bool NotNull, bool HasDefault, GeneratedValue Generated);

/// <summary>The <c>[schema]</c> and <c>[grants]</c> sections of a contract snapshot: the database a release's processes use and the privileges they hold.</summary>
internal sealed record DatabaseSections(
    string Migration,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, SnapshotColumn>> Tables,
    IReadOnlyDictionary<string, IReadOnlyList<string>> GrantSets)
{
    /// <summary>The role name the snapshot's grant statements are written for.</summary>
    public const string SnapshotRole = "\"runtime_role\"";

    /// <summary>Reads the sections from a snapshot, or from <c>contracts/previous-release.txt</c>, whose first line names the release.</summary>
    public static DatabaseSections Parse(string text)
    {
        string? section = null, migration = null, table = null, set = null;
        var tables = new Dictionary<string, Dictionary<string, SnapshotColumn>>(StringComparer.Ordinal);
        var grants = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n'))
        {
            if (line.StartsWith('[')) { section = line.Trim(); continue; }
            if (section == "[schema]")
            {
                if (line.StartsWith("migration ", StringComparison.Ordinal)) migration = line["migration ".Length..];
                else if (line.StartsWith("table ", StringComparison.Ordinal)) tables[table = line["table ".Length..]] = new(StringComparer.Ordinal);
                else if (line.StartsWith("  column ", StringComparison.Ordinal))
                {
                    var rest = line["  column ".Length..];
                    var name = rest[..rest.IndexOf(' ')];
                    var type = rest[(name.Length + 1)..];
                    // The default is always last and its SQL may contain anything, so it is cut off before the required marker is read.
                    var defaultAt = type.IndexOf(" default ", StringComparison.Ordinal);
                    var sql = defaultAt >= 0 ? type[(defaultAt + " default ".Length)..] : "";
                    if (defaultAt >= 0) type = type[..defaultAt];
                    var required = type.EndsWith(" required", StringComparison.Ordinal);
                    var generated = sql.StartsWith("GENERATED ALWAYS AS IDENTITY", StringComparison.Ordinal) ? GeneratedValue.IdentityAlways
                        : sql.StartsWith("GENERATED ALWAYS AS (", StringComparison.Ordinal) ? GeneratedValue.Computed
                        : GeneratedValue.None;
                    tables[table ?? throw new FormatException($"Column outside a table: {line}")][name] =
                        new(required ? type[..^" required".Length] : type, required, defaultAt >= 0, generated);
                }
            }
            else if (section == "[grants]")
            {
                if (line.StartsWith("set ", StringComparison.Ordinal)) grants[set = line["set ".Length..]] = [];
                else if (line.StartsWith("  ", StringComparison.Ordinal)) grants[set ?? throw new FormatException($"Statement outside a grant set: {line}")].Add(line.Trim());
            }
        }

        return new(migration ?? throw new FormatException("The snapshot has no [schema] section with a head migration."),
            tables.ToDictionary(x => x.Key, x => (IReadOnlyDictionary<string, SnapshotColumn>)x.Value, StringComparer.Ordinal),
            grants.ToDictionary(x => x.Key, x => (IReadOnlyList<string>)x.Value, StringComparer.Ordinal));
    }
}

/// <summary>
/// Compares a migrated database with the sections of the previous release: whether that release's processes still find the tables, columns and
/// privileges they use.
/// </summary>
internal static class ReleaseCompatibility
{
    private const string UserSchemas = "n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname NOT LIKE 'pg\\_%'";

    /// <summary>The schemas, tables, columns and sequences outside the system schemas: their names, kinds, oids and column numbers.</summary>
    private const string Objects = $"""
        SELECT 'schema ' || quote_ident(n.nspname) AS name, 'schema' AS kind, n.oid, 0::int2 AS attnum FROM pg_namespace n WHERE {UserSchemas}
        UNION ALL
        SELECT 'table ' || c.oid::regclass, 'table', c.oid, 0::int2
        FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.relkind IN ('r', 'p', 'v', 'm', 'f') AND {UserSchemas}
        UNION ALL
        SELECT 'column ' || c.oid::regclass || '.' || quote_ident(a.attname), 'column', c.oid, a.attnum
        FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE c.relkind IN ('r', 'p', 'v', 'm', 'f') AND a.attnum > 0 AND NOT a.attisdropped AND {UserSchemas}
        UNION ALL
        SELECT 'sequence ' || c.oid::regclass, 'sequence', c.oid, 0::int2
        FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.relkind = 'S' AND {UserSchemas}
        """;

    public static string RepositoryFile(params string[] path)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Corfedo.slnx"))) return Path.Combine([directory.FullName, .. path]);
        throw new InvalidOperationException("The test assembly is not inside a Corfedo platform checkout.");
    }

    /// <summary>The columns of every table, view and foreign table outside the system schemas, by <c>schema.table</c> and column name.</summary>
    public static async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, CatalogColumn>>> ReadColumnsAsync(string connection, CancellationToken ct)
    {
        var columns = new Dictionary<string, Dictionary<string, CatalogColumn>>(StringComparer.Ordinal);
        foreach (var row in await QueryAsync(connection, $"""
            SELECT n.nspname || '.' || c.relname, a.attname, format_type(a.atttypid, a.atttypmod), a.attnotnull,
                   a.atthasdef OR a.attidentity <> '' OR a.attgenerated <> '',
                   CASE WHEN a.attgenerated <> '' THEN 1 WHEN a.attidentity = 'a' THEN 2 ELSE 0 END
            FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind IN ('r', 'p', 'v', 'm', 'f') AND a.attnum > 0 AND NOT a.attisdropped AND {UserSchemas}
            """, ct))
        {
            var table = (string)row[0];
            if (!columns.TryGetValue(table, out var named)) columns[table] = named = new(StringComparer.Ordinal);
            named[(string)row[1]] = new((string)row[2], (bool)row[3], (bool)row[4], (GeneratedValue)(int)row[5]);
        }

        return columns.ToDictionary(x => x.Key, x => (IReadOnlyDictionary<string, CatalogColumn>)x.Value, StringComparer.Ordinal);
    }

    /// <summary>
    /// A table or column the previous release maps that is gone or has another type, a column it maps as nullable that is <c>NOT NULL</c>, a
    /// column it maps with a default that has none, which its inserts omit when the value is the CLR default, a column it maps that is a computed
    /// or <c>GENERATED ALWAYS</c> identity column of another kind than it records, which its inserts and updates may write, and a column of a table
    /// it maps that it does not map, which is <c>NOT NULL</c> without a default, so its inserts fail.
    /// </summary>
    public static List<string> SchemaFindings(DatabaseSections previous, IReadOnlyDictionary<string, IReadOnlyDictionary<string, CatalogColumn>> database)
    {
        var findings = new List<string>();
        foreach (var (table, mapped) in previous.Tables)
        {
            if (!database.TryGetValue(table, out var columns)) { findings.Add($"table {table} does not exist"); continue; }
            foreach (var (name, column) in mapped)
            {
                if (!columns.TryGetValue(name, out var actual)) findings.Add($"column {table}.{name} does not exist");
                else if (actual.Type != column.Type) findings.Add($"column {table}.{name} is {actual.Type}, the previous release maps {column.Type}");
                else
                {
                    if (actual.NotNull && !column.Required) findings.Add($"column {table}.{name} is NOT NULL, the previous release maps it as nullable");
                    if (column.HasDefault && !actual.HasDefault)
                        findings.Add($"column {table}.{name} has no default, and the previous release's inserts rely on one");
                    if (actual.Generated != GeneratedValue.None && actual.Generated != column.Generated)
                        findings.Add(column.Generated == GeneratedValue.None
                            ? $"column {table}.{name} is {Describe(actual.Generated)}, and the previous release's inserts and updates write it"
                            : $"column {table}.{name} is {Describe(actual.Generated)}, the previous release maps {Describe(column.Generated)}");
                }
            }

            foreach (var (name, actual) in columns)
                if (!mapped.ContainsKey(name) && actual.NotNull && !actual.HasDefault)
                    findings.Add($"column {table}.{name} is NOT NULL without a default, and the previous release's inserts omit it");
        }

        return findings;

        static string Describe(GeneratedValue generated) =>
            generated == GeneratedValue.Computed ? "a generated column" : "an identity column GENERATED ALWAYS";
    }

    /// <summary>The schemas, tables, columns and sequences of the database outside the system schemas, named as the grant findings name them.</summary>
    public static async Task<IReadOnlySet<string>> ReadObjectsAsync(string connection, CancellationToken ct) =>
        (await QueryAsync(connection, $"SELECT name FROM ({Objects}) o", ct)).Select(x => (string)x[0]).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Applies each grant set's statements of the previous release to one new role and this release's statements of the same set to another, and
    /// lists every privilege on <paramref name="objects"/> the first role holds that the second does not, a set this release does not have, and a
    /// statement that fails. Statements on all tables or sequences of a schema also cover objects the previous release does not have, so
    /// <paramref name="objects"/> are those of a database at its head migration.
    /// </summary>
    public static async Task<List<string>> GrantFindingsAsync(PostgresDatabase database, DatabaseSections previous, IReadOnlySet<string> objects, CancellationToken ct)
    {
        var findings = new List<string>();
        foreach (var (set, statements) in previous.GrantSets)
        {
            if (!Enum.TryParse<GrantSet>(set, out var current)) { findings.Add($"grant set {set} does not exist"); continue; }
            // Roles without grant sets, which the database drops with itself.
            var before = new NpgsqlConnectionStringBuilder(await database.CreateConnectionAsync()).Username!;
            var after = new NpgsqlConnectionStringBuilder(await database.CreateConnectionAsync()).Username!;
            await using (var connection = new NpgsqlConnection(database.ConnectionString))
            {
                await connection.OpenAsync(ct);
                foreach (var statement in statements)
                {
                    await using var command = new NpgsqlCommand(statement.Replace(DatabaseSections.SnapshotRole, $"\"{before}\"", StringComparison.Ordinal), connection);
                    try { await command.ExecuteNonQueryAsync(ct); }
                    catch (PostgresException failure) { findings.Add($"grant set {set}: {statement} fails: {failure.MessageText}"); }
                }

                await using var grant = new NpgsqlCommand(DatabaseGrants.Sql(current, after), connection);
                await grant.ExecuteNonQueryAsync(ct);
            }

            var held = await PrivilegesAsync(database.ConnectionString, after, ct);
            findings.AddRange((await PrivilegesAsync(database.ConnectionString, before, ct))
                .Where(x => objects.Contains(x[..x.LastIndexOf(' ')]) && !held.Contains(x))
                .Select(x => $"grant set {set} does not give {x}"));
        }

        return findings;
    }

    /// <summary>The privileges <paramref name="role"/> holds, directly or through PUBLIC, on the schemas, tables, columns and sequences outside the system schemas.</summary>
    private static async Task<HashSet<string>> PrivilegesAsync(string connection, string role, CancellationToken ct)
    {
        var privileges = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in await QueryAsync(connection, $"""
            SELECT o.name || ' ' || p
            FROM ({Objects}) o, unnest(CASE o.kind
                WHEN 'schema' THEN ARRAY['USAGE', 'CREATE']
                WHEN 'table' THEN ARRAY['SELECT', 'INSERT', 'UPDATE', 'DELETE', 'TRUNCATE', 'REFERENCES', 'TRIGGER']
                WHEN 'column' THEN ARRAY['SELECT', 'INSERT', 'UPDATE', 'REFERENCES']
                ELSE ARRAY['USAGE', 'SELECT', 'UPDATE'] END) p
            WHERE CASE o.kind
                WHEN 'schema' THEN has_schema_privilege($1::name, o.oid, p)
                WHEN 'table' THEN has_table_privilege($1::name, o.oid, p)
                WHEN 'column' THEN has_column_privilege($1::name, o.oid, o.attnum, p)
                ELSE has_sequence_privilege($1::name, o.oid, p) END
            """, ct, role))
            privileges.Add((string)row[0]);
        return privileges;
    }

    private static async Task<List<object[]>> QueryAsync(string connection, string sql, CancellationToken ct, params object[] parameters)
    {
        await using var session = new NpgsqlConnection(connection);
        await session.OpenAsync(ct);
        await using var command = new NpgsqlCommand(sql, session);
        foreach (var parameter in parameters) command.Parameters.Add(new() { Value = parameter });
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<object[]>();
        while (await reader.ReadAsync(ct))
        {
            var row = new object[reader.FieldCount];
            reader.GetValues(row);
            rows.Add(row);
        }

        return rows;
    }
}
