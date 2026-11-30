using Corfedo.Features.Fleet;
using Corfedo.Host.Composition;
using Corfedo.Identity.ApiKeys;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Security;

namespace Corfedo.Host.Commands;

/// <summary>
/// The configuration the operator commands read from the <c>CORFEDO_</c> environment, by section: the connections they require and the
/// sections they bind. <c>describe-configuration</c> reports this table.
/// </summary>
public static class CommandConfiguration
{
    /// <summary>The deployment credential of every command that reads or changes the database.</summary>
    public const string MigrationConnection = "ConnectionStrings:Migration";

    /// <summary>The file that holds the deployment credential's password, for a connection string without one.</summary>
    public const string MigrationPasswordFile = DatabaseLogin.PasswordFiles + ":Migration";

    private static readonly string[] OAuthAdministration =
        ["api-key create", "api-key revoke", "api-key set-keys", "api-key status", "oauth-connection revoke", "oauth-connection status", "service-account create"];

    private static readonly string[] DeploymentCredential =
        ["artifact-storage configure", "artifact-storage status", "connections apply", "engine-node drain", "engine-node resume", "engine-node revoke",
            "engine-node status",
            "failed-events discard", "failed-events list", "failed-events rerun", "migrate", "network-policy clear", "network-policy status", "recovery issue",
            "serving-policy configure", "serving-status", .. OAuthAdministration];

    /// <summary>Each section and the commands that read it.</summary>
    public static IReadOnlyList<(string Section, string[] Commands)> Sections { get; } =
    [
        (MigrationConnection, DeploymentCredential),
        (MigrationPasswordFile, DeploymentCredential),
        (DatabaseGrants.Section, ["migrate"]),
        (ApiKeyLimits.Section, OAuthAdministration),
        (HostingOptions.Section, ["api-key create", "api-key set-keys", "recovery issue"]),
        (FleetPolicy.Section, ["engine-node drain", "engine-node resume", "engine-node revoke", "engine-node status"]),
        (SecretKeyOptions.Section, ["connections apply"])
    ];

    /// <summary>The deployment login of <paramref name="configuration"/>, or a failure that names the variable to set for <paramref name="purpose"/>.</summary>
    public static DatabaseLogin DeploymentLogin(this IConfiguration configuration, string purpose) =>
        new("Migration", configuration.Required(MigrationConnection, purpose), configuration[MigrationPasswordFile]);
}
