using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Security;

namespace Corfedo.Testing.Identity;

/// <summary>Stages a workspace sign-in connection with its working revision 1 and client secret, optionally in the allowed set.</summary>
public static class SignInConnectionSeed
{
    /// <summary>The client secret of a connection staged without one.</summary>
    public const string DefaultSecret = "fixture-secret";

    public static SignInConnection Add(CorfedoDbContext db, SecretStorage secrets, Guid tenant, Guid connection, string issuer, string clientId,
        string clientSecret = DefaultSecret, bool allowed = true, bool preferred = false, string name = "Sign in",
        SignInConnectionState state = SignInConnectionState.Enabled)
    {
        var row = new SignInConnection
        {
            TenantId = tenant, ConnectionId = connection, Name = name, State = state, WorkingRevision = 1, LastConfigurationRevision = 1,
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.SignInConnections.Add(row);
        db.SignInConnectionRevisions.Add(new()
        {
            TenantId = tenant, ConnectionId = connection, Revision = 1, Issuer = issuer, ClientId = clientId,
            SecretId = secrets.AddSignIn(tenant, System.Text.Encoding.UTF8.GetBytes(clientSecret)), CreatedAt = DateTimeOffset.UtcNow
        });
        if (allowed) db.TenantSignInConnections.Add(new() { TenantId = tenant, ConnectionId = connection, Preferred = preferred });
        return row;
    }
}
