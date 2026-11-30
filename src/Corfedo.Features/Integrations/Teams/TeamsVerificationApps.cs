using System.Collections.Frozen;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Snapshots;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Integrations.Teams;

/// <summary>What ingress needs of an app: its tenant, state and Entra application ID, which a Bot Connector token's audience must be.</summary>
public sealed record TeamsVerificationApp
{
    public required Guid AppId { get; init; }
    public Guid? TenantId { get; init; }
    public Guid? ApplicationId { get; init; }
    public required IntegrationAppState State { get; init; }

    public override string ToString() => $"{nameof(TeamsVerificationApp)} {AppId:N}";
}

/// <summary>Loads apps by Corfedo app ID for ingress. The webhooks role holds no Teams credential. A value depends only on its app's
/// announcements.</summary>
public sealed class TeamsVerificationSource(DbContextOptions<CorfedoDbContext> database) : ISnapshotSource<Guid, TeamsVerificationApp>
{
    private const long AppBytes = 256;

    public static string Name => "TeamsVerificationApp";
    public static IReadOnlySet<ChangeKind> Kinds { get; } = FrozenSet.Create(ChangeKind.IntegrationApp);

    public async Task<TeamsVerificationApp?> LoadAsync(Guid appId, long maximumBytes, CancellationToken cancellationToken)
    {
        await using var db = new CorfedoDbContext(database, new DatabaseAccessScope { Kind = DatabaseAccessKind.System });
        return await (from a in db.AcrossTenants(db.IntegrationApps).AsNoTracking()
                      join t in db.AcrossTenants(db.TeamsApps).AsNoTracking() on a.AppId equals t.AppId
                      where a.AppId == appId
                      select new TeamsVerificationApp { AppId = a.AppId, TenantId = t.TenantId, ApplicationId = t.ApplicationId, State = a.State })
            .SingleOrDefaultAsync(cancellationToken);
    }

    public long Size(TeamsVerificationApp value) => AppBytes;

    public void Tags(Guid appId, TeamsVerificationApp value, ICollection<SnapshotTag> tags) => tags.Add(App(appId));

    public void Changed(ChangeFeedRow row, ICollection<SnapshotTag> tags)
    {
        if (row.Kind == ChangeKind.IntegrationApp && Guid.TryParse(row.Key, out var app)) tags.Add(App(app));
    }

    public bool MayAffectLoading(Guid appId, ChangeFeedRow row) => row.Kind == ChangeKind.IntegrationApp && row.Key == appId.ToString("D");

    public Task<SnapshotRefresh<TeamsVerificationApp>?> RefreshAsync(Guid appId, TeamsVerificationApp current, IReadOnlyList<ChangeFeedRow> rows,
        CancellationToken cancellationToken) => Task.FromResult<SnapshotRefresh<TeamsVerificationApp>?>(null);

    private static SnapshotTag App(Guid app) => new(ChangeKind.IntegrationApp, null, app.ToString("D"));
}
