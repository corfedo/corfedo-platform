using System.Collections.Frozen;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Security;
using Corfedo.Runtime.Snapshots;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Integrations.Slack;

/// <summary>What HTTP ingress needs of an app: its identity, state and signing secret, the only credential the webhooks role holds.</summary>
public sealed record SlackVerificationApp
{
    public required Guid AppId { get; init; }
    public Guid? TenantId { get; init; }
    public string? SlackAppId { get; init; }
    public required SlackAppIngress Ingress { get; init; }
    public required IntegrationAppState State { get; init; }
    /// <summary>Absent until a tenant app's signing secret is set, or when this role is not configured with a deployment app's secret.</summary>
    public byte[]? SigningSecret { get; init; }
    /// <summary>A tenant app's signing secret envelope, which a URL verification checks.</summary>
    public Guid? SigningSecretId { get; init; }

    public override string ToString() => $"{nameof(SlackVerificationApp)} {AppId:N}";
}

/// <summary>
/// Loads apps by Corfedo app ID for HTTP ingress. A tenant app's signing secret comes from its verification envelope, a deployment app's
/// from this role's configuration. A value depends only on its app's announcements.
/// </summary>
public sealed class SlackVerificationSource(DbContextOptions<CorfedoDbContext> database, SecretEncryption encryption, SlackDeploymentApps deployment)
    : ISnapshotSource<Guid, SlackVerificationApp>
{
    private const long AppBytes = 512;

    public static string Name => "SlackVerificationApp";
    public static IReadOnlySet<ChangeKind> Kinds { get; } = FrozenSet.Create(ChangeKind.IntegrationApp);

    public async Task<SlackVerificationApp?> LoadAsync(Guid appId, long maximumBytes, CancellationToken cancellationToken)
    {
        await using var db = new CorfedoDbContext(database, new DatabaseAccessScope { Kind = DatabaseAccessKind.System });
        var row = await (from a in db.AcrossTenants(db.IntegrationApps).AsNoTracking()
                         join s in db.AcrossTenants(db.SlackApps).AsNoTracking() on a.AppId equals s.AppId
                         where a.AppId == appId
                         select new { a.State, Slack = s }).SingleOrDefaultAsync(cancellationToken);
        if (row is null) return null;
        var app = row.Slack;
        byte[]? secret = null;
        if (app.TenantId is { } tenant && app.SigningSecretId is { } secretId)
        {
            var envelope = await db.AcrossTenants(db.VerificationSecrets).AsNoTracking()
                .SingleAsync(x => x.SecretId == secretId && x.TenantId == tenant && x.Purpose == SlackAppHandlers.SigningSecretPurpose, cancellationToken);
            secret = encryption.Decrypt(envelope.SecretId, envelope.TenantId, envelope.Purpose,
                new() { KeyId = envelope.KeyId, Nonce = envelope.Nonce, Ciphertext = envelope.Ciphertext, Tag = envelope.Tag });
        }
        else if (app.TenantId is null && deployment.Find(app.AppId)?.SigningSecret is { } configured)
            secret = System.Text.Encoding.UTF8.GetBytes(configured);
        return new SlackVerificationApp
        {
            AppId = app.AppId, TenantId = app.TenantId, SlackAppId = app.SlackAppId, Ingress = app.Ingress, State = row.State, SigningSecret = secret,
            SigningSecretId = app.TenantId is null ? null : app.SigningSecretId
        };
    }

    public long Size(SlackVerificationApp value) => AppBytes;

    public void Tags(Guid appId, SlackVerificationApp value, ICollection<SnapshotTag> tags) => tags.Add(App(appId));

    public void Changed(ChangeFeedRow row, ICollection<SnapshotTag> tags)
    {
        if (row.Kind == ChangeKind.IntegrationApp && Guid.TryParse(row.Key, out var app)) tags.Add(App(app));
    }

    public bool MayAffectLoading(Guid appId, ChangeFeedRow row) => row.Kind == ChangeKind.IntegrationApp && row.Key == appId.ToString("D");

    public Task<SnapshotRefresh<SlackVerificationApp>?> RefreshAsync(Guid appId, SlackVerificationApp current, IReadOnlyList<ChangeFeedRow> rows,
        CancellationToken cancellationToken) => Task.FromResult<SnapshotRefresh<SlackVerificationApp>?>(null);

    private static SnapshotTag App(Guid app) => new(ChangeKind.IntegrationApp, null, app.ToString("D"));
}
