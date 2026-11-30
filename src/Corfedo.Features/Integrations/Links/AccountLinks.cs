using Corfedo.Contracts.Integrations;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Integrations.Links;

/// <summary>Shared rules of external account links.</summary>
public static class AccountLinks
{
    /// <summary>Whether the external user or the actor already has a link in the installation; each may hold one.</summary>
    public static Task<bool> LinkedAsync(CorfedoDbContext db, Guid installation, string externalUserId, Guid actor, CancellationToken cancellationToken) =>
        db.IntegrationAccountLinks.AnyAsync(x => x.InstallationId == installation && (x.ExternalUserId == externalUserId || x.ActorId == actor), cancellationToken);

    public static IAccountLinkProvider? Provider(IEnumerable<IAccountLinkProvider> providers, IntegrationProvider kind) =>
        providers.FirstOrDefault(x => x.Provider == kind);

    public static AccountLinkInstallation Installation(IntegrationInstallation x) =>
        new() { InstallationId = x.InstallationId, AppId = x.AppId, ExternalWorkspaceId = x.ExternalWorkspaceId };

    public static IntegrationAccountLinkSummary Summary(IntegrationAccountLink link, IntegrationInstallation installation) => new()
    {
        LinkId = link.LinkId, InstallationId = link.InstallationId, Provider = (IntegrationProviderKind)installation.Provider,
        ExternalWorkspaceName = installation.ExternalWorkspaceName, ExternalDisplayName = link.ExternalDisplayName, LinkedAt = link.CreatedAt
    };

    public static AuditEntry Unlinked(IntegrationAccountLink link, string workspaceName, AccountUnlinkCause cause) =>
        AuditActions.IntegrationAccountUnlinked.For(AuditRef.IntegrationInstallation(link.InstallationId, workspaceName),
                new() { ExternalUserId = link.ExternalUserId, Cause = cause })
            .With(Data.Entities.Audit.AuditReferenceRole.Member, AuditRef.Actor(link.ActorId));

    /// <summary>The notice of a removed link, for its person in the provider.</summary>
    public static IntegrationAccountUnlinked UnlinkedEvent(IntegrationAccountLink link, IntegrationUnlinkCause cause) => new()
    {
        EventId = Guid.NewGuid(), TenantId = link.TenantId, InstallationId = link.InstallationId, ExternalUserId = link.ExternalUserId, Cause = cause
    };
}
