using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Corfedo.Runtime.Persistence;

/// <summary>The privilege sets of the platform's database roles; a login role may hold several.</summary>
public enum GrantSet
{
    /// <summary>Product operations of every resource role.</summary>
    Runtime,
    /// <summary>Browser and issuer sign-in on the authentication connection.</summary>
    Authentication,
    /// <summary>OAuth lifecycle writes of the issuer, in addition to <see cref="Authentication"/>.</summary>
    OAuthIssuer,
    /// <summary>Read-only credential validation of API and MCP processes that delegate to a Gateway.</summary>
    OAuthValidation,
    /// <summary>Provider request verification and inbound records of the webhooks role, without credentials that act in a provider.</summary>
    Webhooks
}

/// <summary>
/// Applies the grant templates shipped with the platform to named database roles. <c>migrate</c> applies them after the
/// schema migrations, so grants on new tables arrive with the release. Each role first loses its privileges on the
/// platform schemas, so a privilege a release drops from a template does not remain on upgraded databases. The roles of the
/// runtime grant set also get Corfedo Work's runtime privileges on its framework schema, which Work grants as a desired state
/// outside the platform schemas.
/// </summary>
public static partial class DatabaseGrants
{
    /// <summary>The configuration section whose key per grant set, named after <see cref="GrantSet"/>, is a comma-separated list of role names.</summary>
    public const string Section = "Database:Grants";

    private static readonly Dictionary<GrantSet, string> Templates = new()
    {
        [GrantSet.Runtime] = "runtime-grants.sql",
        [GrantSet.Authentication] = "authentication-grants.sql",
        [GrantSet.OAuthIssuer] = "oauth-issuer-grants.sql",
        [GrantSet.OAuthValidation] = "oauth-validation-grants.sql",
        [GrantSet.Webhooks] = "webhooks-grants.sql"
    };

    /// <summary>The platform schemas: every schema a template grants usage on.</summary>
    public static readonly IReadOnlyList<string> Schemas = Templates.Values
        .SelectMany(template => SchemaUsage().Matches(Template(template)).SelectMany(match => match.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries)))
        .Distinct().Order(StringComparer.Ordinal).ToArray();

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$")]
    private static partial Regex RoleName();

    [GeneratedRegex(@"^GRANT USAGE ON SCHEMA ([a-z_, ]+) TO ", RegexOptions.Multiline)]
    private static partial Regex SchemaUsage();

    /// <summary>The grant set's statements for <paramref name="role"/>.</summary>
    public static string Sql(GrantSet set, string role) =>
        Template(Templates[set]).Replace("{runtime_role}", Quote(role), StringComparison.Ordinal) + "\n";

    /// <summary>Removes every privilege <paramref name="role"/> holds on the platform schemas' tables, sequences and the schemas themselves.</summary>
    public static string RevokeSql(string role)
    {
        var schemas = string.Join(", ", Schemas);
        return $"""
            REVOKE ALL ON ALL TABLES IN SCHEMA {schemas} FROM {Quote(role)};
            REVOKE ALL ON ALL SEQUENCES IN SCHEMA {schemas} FROM {Quote(role)};
            REVOKE USAGE ON SCHEMA {schemas} FROM {Quote(role)};

            """;
    }

    private static string Quote(string role) => RoleName().IsMatch(role)
        ? $"\"{role}\""
        : throw new InvalidOperationException($"Database role name '{role}' must be a lowercase PostgreSQL identifier.");

    private static string Template(string name)
    {
        using var stream = typeof(DatabaseGrants).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Missing grant template {name}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>The roles named in <see cref="Section"/> of <paramref name="configuration"/>; the runtime grant set must name at least one role.</summary>
    public static IReadOnlyList<(GrantSet Set, string Role)> From(IConfiguration configuration)
    {
        var grants = Enum.GetValues<GrantSet>().SelectMany(set => (configuration[$"{Section}:{set}"] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(role => (set, role))).ToArray();
        if (!grants.Any(x => x.set == GrantSet.Runtime))
        {
            string Variable(GrantSet set) => $"CORFEDO_{Section.Replace(":", "__", StringComparison.Ordinal)}__{set}";
            throw new InvalidOperationException($"Set {Variable(GrantSet.Runtime)} to the runtime database role; "
                + string.Join(", ", Enum.GetValues<GrantSet>().Skip(1).Select(Variable)) + " name the other roles.");
        }

        return grants;
    }

    /// <summary>
    /// Revokes each named role's platform privileges, then applies every grant, in one transaction with the deployment
    /// credential, and then Corfedo Work's runtime privileges to the runtime roles. REVOKE removes only privileges this
    /// credential granted, so the same credential must apply them.
    /// </summary>
    public static async Task ApplyAsync(DatabaseLogin login, IEnumerable<(GrantSet Set, string Role)> grants, CancellationToken cancellationToken)
    {
        await using var dataSource = DatabasePools.Unpooled(login);
        await ApplyOverAsync(dataSource, grants, cancellationToken);
    }

    /// <summary>The grants of <see cref="ApplyAsync"/> over connections of <paramref name="dataSource"/>.</summary>
    internal static async Task ApplyOverAsync(NpgsqlDataSource dataSource, IEnumerable<(GrantSet Set, string Role)> grants, CancellationToken cancellationToken)
    {
        grants = grants.ToArray();
        var sql = string.Concat(grants.Select(x => x.Role).Distinct(StringComparer.Ordinal).Select(RevokeSql))
            + string.Concat(grants.Select(x => Sql(x.Set, x.Role)));
        if (sql.Length == 0) return;
        await using (var connection = await dataSource.OpenConnectionAsync(cancellationToken))
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        var runtime = grants.Where(x => x.Set == GrantSet.Runtime).Select(x => x.Role).Distinct(StringComparer.Ordinal).ToArray();
        if (runtime.Length > 0) await SchemaMigration.ApplyWorkAsync(dataSource, runtime, cancellationToken);
    }
}
