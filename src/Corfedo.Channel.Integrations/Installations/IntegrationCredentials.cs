using System.Collections.Frozen;
using System.Text;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Corfedo.Features.Integrations.Slack;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Security;
using Corfedo.Runtime.Snapshots;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Integrations.Installations;

/// <summary>
/// What the integrations role needs of an installation to act through it: its provider, whether it is eligible, its revision, profile and
/// selection, and Slack's part: the granted bot scopes and, while eligible, the bot token. An installation is eligible while it is active and its
/// app is not disabled, and a Slack installation while it also holds its bot token; a draft app is a setup state, not a revocation, and new
/// events reach only ready apps, which ingress enforces.
/// </summary>
public sealed record IntegrationCredential
{
    public required Guid InstallationId { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid AppId { get; init; }
    public required IntegrationProvider Provider { get; init; }
    public required bool Eligible { get; init; }
    public required long Revision { get; init; }
    public Guid? ProfileId { get; init; }
    public required ResourceSelection Selection { get; init; }
    /// <summary>The bot scopes Slack granted at the last install; Slack removes none from a token without revoking it. Empty for other providers.</summary>
    public required IReadOnlyList<string> Scopes { get; init; }
    /// <summary>The Slack bot token; absent unless eligible, and for other providers.</summary>
    public string? BotToken { get; init; }

    /// <summary>Whether the installation was granted every one of the scopes.</summary>
    public bool Grants(IReadOnlyList<string> scopes) => scopes.All(Scopes.Contains);

    public override string ToString() => $"{nameof(IntegrationCredential)} {InstallationId:N}";
}

/// <summary>
/// Loads installations by ID with their app's state and, for a Slack installation while eligible, the decrypted bot token. A value depends on its installation's and
/// its app's announcements, so a suspension, uninstall, reauthorization, token replacement or app disable reaches the next read once the
/// change feed applies it.
/// </summary>
public sealed class IntegrationCredentialSource(DbContextOptions<CorfedoDbContext> database, SecretEncryption encryption)
    : ISnapshotSource<Guid, IntegrationCredential>
{
    private const long CredentialBytes = 1024;

    public static string Name => "IntegrationCredential";
    public static IReadOnlySet<ChangeKind> Kinds { get; } = FrozenSet.Create(ChangeKind.IntegrationInstallation, ChangeKind.IntegrationApp);

    public async Task<IntegrationCredential?> LoadAsync(Guid installationId, long maximumBytes, CancellationToken cancellationToken)
    {
        IntegrationInstallation installation;
        IntegrationAppState app;
        await using (var db = new CorfedoDbContext(database, new DatabaseAccessScope { Kind = DatabaseAccessKind.System }))
        {
            var row = await (from i in db.AcrossTenants(db.IntegrationInstallations).AsNoTracking()
                             join a in db.AcrossTenants(db.IntegrationApps).AsNoTracking() on i.AppId equals a.AppId
                             where i.InstallationId == installationId
                             select new { Installation = i, App = a.State }).SingleOrDefaultAsync(cancellationToken);
            if (row is null) return null;
            (installation, app) = (row.Installation, row.App);
        }
        var eligible = installation.State == IntegrationInstallationState.Active && app != IntegrationAppState.Disabled;
        string? token = null;
        if (eligible && installation.Provider == IntegrationProvider.Slack)
        {
            if (installation.CredentialSecretId is { } secret)
            {
                await using var db = new CorfedoDbContext(database, new DatabaseAccessScope { Kind = DatabaseAccessKind.System, TenantId = installation.TenantId });
                token = Encoding.UTF8.GetString(await new SecretStorage(db, encryption).ReadTenantAsync(secret, SlackInstallHandlers.BotTokenPurpose, cancellationToken));
            }
            else eligible = false;
        }
        return new()
        {
            InstallationId = installation.InstallationId, TenantId = installation.TenantId, AppId = installation.AppId, Provider = installation.Provider,
            Eligible = eligible,
            Revision = installation.Revision, ProfileId = installation.ProfileId, Scopes = installation.Scopes, BotToken = token,
            Selection = new()
            {
                Repositories = installation.Selection.Mode == IntegrationSelectionMode.All ? ResourceKindSelection.All
                    : new() { Mode = ResourceSelectionMode.Only, Ids = installation.Selection.RepositoryIds }
            }
        };
    }

    public long Size(IntegrationCredential value) => CredentialBytes + 8L * value.Selection.Repositories.Ids.Count + 64L * value.Scopes.Count;

    public void Tags(Guid installationId, IntegrationCredential value, ICollection<SnapshotTag> tags)
    {
        tags.Add(Installation(value.TenantId, installationId));
        tags.Add(App(value.AppId));
    }

    public void Changed(ChangeFeedRow row, ICollection<SnapshotTag> tags)
    {
        if (row.Kind == ChangeKind.IntegrationInstallation && row.TenantId is { } tenant && Guid.TryParse(row.Key, out var installation))
            tags.Add(Installation(tenant, installation));
        else if (row.Kind == ChangeKind.IntegrationApp && Guid.TryParse(row.Key, out var app)) tags.Add(App(app));
    }

    // The app of a loading installation is not known yet, so every app change may affect it.
    public bool MayAffectLoading(Guid installationId, ChangeFeedRow row) =>
        row.Kind == ChangeKind.IntegrationApp
        || (row.Kind == ChangeKind.IntegrationInstallation && row.Key == installationId.ToString("D"));

    public Task<SnapshotRefresh<IntegrationCredential>?> RefreshAsync(Guid installationId, IntegrationCredential current, IReadOnlyList<ChangeFeedRow> rows,
        CancellationToken cancellationToken) => Task.FromResult<SnapshotRefresh<IntegrationCredential>?>(null);

    private static SnapshotTag Installation(Guid tenant, Guid installation) => new(ChangeKind.IntegrationInstallation, tenant, installation.ToString("D"));
    private static SnapshotTag App(Guid app) => new(ChangeKind.IntegrationApp, null, app.ToString("D"));
}

public static class IntegrationCredentials
{
    /// <summary>The tenant's installation while it is eligible; null when it is unknown or not eligible.</summary>
    public static async ValueTask<IntegrationCredential?> EligibleAsync(this SnapshotStore<Guid, IntegrationCredential> credentials, Guid tenantId,
        Guid installationId, CancellationToken cancellationToken) =>
        await credentials.GetAsync(installationId, cancellationToken) is { Eligible: true } credential && credential.TenantId == tenantId ? credential : null;

    /// <summary>The tenant's installation while it is eligible; otherwise an <see cref="FailureCode.Unauthenticated"/> failure.</summary>
    public static async ValueTask<IntegrationCredential> RequireAsync(this SnapshotStore<Guid, IntegrationCredential> credentials, Guid tenantId,
        Guid installationId, CancellationToken cancellationToken) =>
        await credentials.EligibleAsync(tenantId, installationId, cancellationToken)
        ?? throw new OperationFailure(FailureCode.Unauthenticated, "The integration installation is not eligible.");
}
