using Microsoft.Extensions.Configuration;

namespace Corfedo.Runtime.Persistence;

/// <summary>
/// The database logins of a process: the runtime product credential and the separate authentication credential, each a connection string
/// of the <c>ConnectionStrings</c> section with its optional password file (<see cref="DatabaseLogin"/>).
/// </summary>
public sealed record DatabaseConnections
{
    /// <summary>The ordinary runtime credential (<c>ConnectionStrings:Corfedo</c>).</summary>
    public required DatabaseLogin Corfedo { get; init; }
    /// <summary>The credential of browser sign-in storage (<c>ConnectionStrings:Authentication</c>).</summary>
    public DatabaseLogin? Authentication { get; init; }

    /// <summary>The logins <paramref name="configuration"/> names; the runtime credential is required.</summary>
    public static DatabaseConnections Read(IConfiguration configuration) => new()
    {
        Corfedo = DatabaseLogin.Read(configuration, nameof(Corfedo)) ?? throw new InvalidOperationException("ConnectionStrings:Corfedo is required."),
        Authentication = DatabaseLogin.Read(configuration, nameof(Authentication))
    };

    /// <summary>The authentication credential, required by the services that read it.</summary>
    public DatabaseLogin RequireAuthentication() =>
        Authentication ?? throw new InvalidOperationException("ConnectionStrings:Authentication is required.");
}
