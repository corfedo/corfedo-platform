using System.Text;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Runtime.Security;

namespace Corfedo.Features.Integrations.Teams;

/// <summary>An app's credential: a deployment app's from this process's configuration, a tenant app's from its tenant secret envelope.</summary>
public sealed class TeamsCredentials(SecretStorage secrets, TeamsDeploymentApps deployment)
{
    public const string ClientSecretPurpose = "teams-client-secret", CertificatePurpose = "teams-certificate";

    /// <summary>The app's credential; null while a tenant app has none, or when this process holds no deployment app credential.</summary>
    public async Task<TeamsCredential?> LoadAsync(TeamsApp app, CancellationToken cancellationToken)
    {
        if (app.TenantId is null) return deployment.Find(app.AppId)?.Credential;
        if (app is not { ApplicationId: { } applicationId, HomeTenantId: { } home, CredentialKind: { } kind, CredentialSecretId: { } secretId }) return null;
        var value = Encoding.UTF8.GetString(await secrets.ReadTenantAsync(secretId, Purpose(kind), cancellationToken));
        return kind == TeamsCredentialKind.Secret
            ? new() { ApplicationId = applicationId, HomeTenantId = home, ClientSecret = value }
            : new() { ApplicationId = applicationId, HomeTenantId = home, CertificatePem = value };
    }

    public static string Purpose(TeamsCredentialKind kind) => kind == TeamsCredentialKind.Secret ? ClientSecretPurpose : CertificatePurpose;
}
