using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Slack;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Integrations.Installations;

/// <summary>Projections of installations for the browser, and the installation lock writers take before changing one.</summary>
internal static class InstallationViews
{
    public static IntegrationInstallationSummary Summary(IntegrationInstallation x, IntegrationApp app, IntegrationInstallationHealth? health) => new()
    {
        InstallationId = x.InstallationId, Provider = (IntegrationProviderKind)x.Provider, ExternalWorkspaceId = x.ExternalWorkspaceId,
        ExternalWorkspaceName = x.ExternalWorkspaceName, Status = (IntegrationInstallationStatus)x.State, InstalledAt = x.InstalledAt, Revision = x.Revision,
        UninstalledAt = x.UninstalledAt,
        // Only Slack grants an installation scopes.
        MissingScopes = x.Provider == IntegrationProvider.Slack ? [.. SlackManifest.BotScopes.Except(x.Scopes, StringComparer.Ordinal)] : [],
        App = new() { AppId = app.AppId, Name = app.Name, Own = app.TenantId is not null, Disabled = app.State == IntegrationAppState.Disabled },
        Health = health
    };

    public static async Task<IntegrationInstallationDetail> DetailAsync(CorfedoDbContext db, IApplicationAccess authorization, TimeProvider time,
        IntegrationInstallation x, CancellationToken cancellationToken)
    {
        var selected = x.Selection.RepositoryIds;
        var app = await db.IntegrationApps.AsNoTracking().SingleAsync(a => a.AppId == x.AppId, cancellationToken);
        return Detail(x, app, await IntegrationQuestions.HealthAsync(db, time, x, app, cancellationToken),
            await db.IntegrationAccountLinks.CountAsync(link => link.InstallationId == x.InstallationId, cancellationToken),
            await ProfileAsync(db, x.ProfileId, cancellationToken),
            await db.Memberships.AsNoTracking().Where(m => m.ActorId == x.InstalledByActorId).Select(m => m.DisplayName).SingleOrDefaultAsync(cancellationToken),
            selected.Length == 0 ? [] : await authorization.Repositories(RepositoryPermissions.MetadataRead).Where(r => selected.Contains(r.RepositoryId))
                .OrderBy(r => r.Name).ThenBy(r => r.RepositoryId)
                .Select(r => new IntegrationSelectedRepository { RepositoryId = r.RepositoryId, Name = r.Name }).ToArrayAsync(cancellationToken));
    }

    private static IntegrationInstallationDetail Detail(IntegrationInstallation x, IntegrationApp app, IntegrationInstallationHealth? health, int linkedAccounts,
        IntegrationProfileSummary? profile, string? installedBy, IReadOnlyList<IntegrationSelectedRepository> repositories) => new()
    {
        Summary = Summary(x, app, health), BotUserId = x.BotUserId, Scopes = x.Scopes, Profile = profile,
        Selection = new() { Mode = (Contracts.Integrations.IntegrationSelectionMode)x.Selection.Mode, RepositoryIds = x.Selection.RepositoryIds },
        Channels = [.. x.Channels.Select(c => new IntegrationChannel { Id = c.Id, Name = c.Name })],
        ChannelMode = (Contracts.Integrations.IntegrationChannelMode)x.ChannelMode, InstalledByActorId = x.InstalledByActorId,
        LinkedAccountCount = linkedAccounts, InstalledByName = installedBy, SelectedRepositories = repositories
    };

    // A deleted profile keeps its row and name; the groups are those of a profile available only to groups.
    private static async Task<IntegrationProfileSummary?> ProfileAsync(CorfedoDbContext db, Guid? profileId, CancellationToken cancellationToken)
    {
        if (profileId is not { } id) return null;
        var profile = await db.AgentProfiles.AsNoTracking().Where(p => p.ProfileId == id)
            .Select(p => new { p.Name, p.IsDeleted, p.Availability }).SingleOrDefaultAsync(cancellationToken);
        if (profile is null) return null;
        var restricted = profile.Availability == AgentProfileAvailability.Groups;
        var groups = restricted
            ? await (from available in db.AgentProfileGroups.AsNoTracking()
                     join g in db.Groups.AsNoTracking() on available.GroupId equals g.GroupId
                     where available.ProfileId == id
                     orderby g.Name
                     select g.Name).ToArrayAsync(cancellationToken)
            : [];
        return new() { ProfileId = id, Name = profile.Name, Deleted = profile.IsDeleted, RestrictedToGroups = restricted, Groups = groups };
    }

    /// <summary>Locks one of the tenant's installations at its expected revision for the caller's transaction.</summary>
    public static async Task<IntegrationInstallation> LockAsync(CorfedoDbContext db, Guid tenant, Guid installationId, long expectedRevision,
        CancellationToken cancellationToken)
    {
        var installation = await db.IntegrationInstallations.FromSqlInterpolated(
                $"SELECT * FROM channels.integration_installations WHERE \"TenantId\" = {tenant} AND \"InstallationId\" = {installationId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken) ?? throw new OperationFailure(FailureCode.NotFound, "The integration does not exist.");
        return installation.Revision == expectedRevision ? installation
            : throw new OperationFailure(FailureCode.RevisionChanged, "The integration changed. Reload before editing.");
    }
}
