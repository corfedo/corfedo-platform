using System.Collections.Frozen;
using System.Text;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Corfedo.Features.Integrations.Teams;
using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Security;
using Corfedo.Runtime.Snapshots;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Integrations.Teams.Credentials;

/// <summary>
/// What the integrations role needs of a Teams app to send as it: its Entra application and, while it has one, its credential. The check
/// record of a tenant app's credential is keyed by <see cref="CredentialId"/>; a deployment app's credential comes from this process's files.
/// </summary>
public sealed record TeamsAppCredential
{
    public required Guid AppId { get; init; }
    public required Guid ApplicationId { get; init; }
    public Guid? CredentialId { get; init; }
    public TeamsCredential? Credential { get; init; }

    public override string ToString() => $"{nameof(TeamsAppCredential)} {AppId:N}";
}

/// <summary>
/// Loads Teams apps by Corfedo app ID with their credential: a tenant app's from its secret envelope, a deployment app's from this process's
/// configuration. A value depends on its app's announcements, so a replaced credential reaches the next read once the change feed applies it.
/// </summary>
public sealed class TeamsAppCredentialSource(DbContextOptions<CorfedoDbContext> database, SecretEncryption encryption, TeamsDeploymentApps deployment)
    : ISnapshotSource<Guid, TeamsAppCredential>
{
    private const long CredentialBytes = 8 * 1024;

    public static string Name => "TeamsAppCredential";
    public static IReadOnlySet<ChangeKind> Kinds { get; } = FrozenSet.Create(ChangeKind.IntegrationApp);

    public async Task<TeamsAppCredential?> LoadAsync(Guid appId, long maximumBytes, CancellationToken cancellationToken)
    {
        TeamsApp? app;
        await using (var db = new CorfedoDbContext(database, new DatabaseAccessScope { Kind = DatabaseAccessKind.System }))
            app = await db.AcrossTenants(db.TeamsApps).AsNoTracking().SingleOrDefaultAsync(x => x.AppId == appId, cancellationToken);
        if (app?.ApplicationId is not { } applicationId) return null;
        if (app.TenantId is not { } tenant)
            return new() { AppId = appId, ApplicationId = applicationId, Credential = deployment.Find(appId)?.Credential };
        if (app is not { HomeTenantId: { } home, CredentialKind: { } kind, CredentialSecretId: { } secretId })
            return new() { AppId = appId, ApplicationId = applicationId };
        await using var scoped = new CorfedoDbContext(database, new DatabaseAccessScope { Kind = DatabaseAccessKind.System, TenantId = tenant });
        var value = Encoding.UTF8.GetString(await new SecretStorage(scoped, encryption).ReadTenantAsync(secretId, TeamsCredentials.Purpose(kind), cancellationToken));
        return new()
        {
            AppId = appId, ApplicationId = applicationId, CredentialId = secretId,
            Credential = kind == TeamsCredentialKind.Secret
                ? new() { ApplicationId = applicationId, HomeTenantId = home, ClientSecret = value }
                : new() { ApplicationId = applicationId, HomeTenantId = home, CertificatePem = value }
        };
    }

    public long Size(TeamsAppCredential value) => CredentialBytes;

    public void Tags(Guid appId, TeamsAppCredential value, ICollection<SnapshotTag> tags) => tags.Add(App(appId));

    public void Changed(ChangeFeedRow row, ICollection<SnapshotTag> tags)
    {
        if (row.Kind == ChangeKind.IntegrationApp && Guid.TryParse(row.Key, out var app)) tags.Add(App(app));
    }

    public bool MayAffectLoading(Guid appId, ChangeFeedRow row) => row.Kind == ChangeKind.IntegrationApp && row.Key == appId.ToString("D");

    public Task<SnapshotRefresh<TeamsAppCredential>?> RefreshAsync(Guid appId, TeamsAppCredential current, IReadOnlyList<ChangeFeedRow> rows,
        CancellationToken cancellationToken) => Task.FromResult<SnapshotRefresh<TeamsAppCredential>?>(null);

    private static SnapshotTag App(Guid app) => new(ChangeKind.IntegrationApp, null, app.ToString("D"));
}
