using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Execution;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Data.Context;

public partial class CorfedoDbContext
{
    public DbSet<IntegrationApp> IntegrationApps => Set<IntegrationApp>();
    public DbSet<IntegrationAppCheck> IntegrationAppChecks => Set<IntegrationAppCheck>();
    public DbSet<SlackApp> SlackApps => Set<SlackApp>();
    public DbSet<SlackSocketLease> SlackSocketLeases => Set<SlackSocketLease>();
    public DbSet<TeamsApp> TeamsApps => Set<TeamsApp>();
    public DbSet<TeamsPendingBinding> TeamsPendingBindings => Set<TeamsPendingBinding>();
    public DbSet<TeamsInstallation> TeamsInstallations => Set<TeamsInstallation>();
    public DbSet<TeamsConversation> TeamsConversations => Set<TeamsConversation>();
    public DbSet<TeamsLinkPrompt> TeamsLinkPrompts => Set<TeamsLinkPrompt>();
    public DbSet<TeamsUserAddress> TeamsUserAddresses => Set<TeamsUserAddress>();
    public DbSet<TeamsDelivery> TeamsDeliveries => Set<TeamsDelivery>();
    public DbSet<IntegrationPendingInstall> IntegrationPendingInstalls => Set<IntegrationPendingInstall>();
    public DbSet<IntegrationInstallation> IntegrationInstallations => Set<IntegrationInstallation>();
    public DbSet<IntegrationAccountLink> IntegrationAccountLinks => Set<IntegrationAccountLink>();
    public DbSet<IntegrationLinkRequest> IntegrationLinkRequests => Set<IntegrationLinkRequest>();
    public DbSet<IntegrationLinkAttempt> IntegrationLinkAttempts => Set<IntegrationLinkAttempt>();
    public DbSet<IntegrationConversationBinding> IntegrationConversationBindings => Set<IntegrationConversationBinding>();
    public DbSet<IntegrationInboundRecord> IntegrationInboundRecords => Set<IntegrationInboundRecord>();
    public DbSet<IntegrationInboundUnanswered> IntegrationInboundUnanswered => Set<IntegrationInboundUnanswered>();
    public DbSet<IntegrationDelivery> IntegrationDeliveries => Set<IntegrationDelivery>();
    public DbSet<IntegrationDeliveryUpload> IntegrationDeliveryUploads => Set<IntegrationDeliveryUpload>();
    public DbSet<SlackDelivery> SlackDeliveries => Set<SlackDelivery>();
    public DbSet<IntegrationSession> IntegrationSessions => Set<IntegrationSession>();
    public DbSet<IntegrationSessionRequest> IntegrationSessionRequests => Set<IntegrationSessionRequest>();
    public DbSet<IntegrationInboundReply> IntegrationInboundReplies => Set<IntegrationInboundReply>();
    public DbSet<IntegrationSend> IntegrationSends => Set<IntegrationSend>();

    private void ApplyChannelFilters(ModelBuilder model)
    {
        // Deployment apps have no tenant and are visible to every tenant.
        model.Entity<IntegrationApp>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == null || x.TenantId == _tenantId);
        model.Entity<SlackApp>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == null || x.TenantId == _tenantId);
        model.Entity<TeamsApp>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == null || x.TenantId == _tenantId);
        model.Entity<TeamsPendingBinding>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<TeamsInstallation>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<TeamsConversation>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<TeamsLinkPrompt>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<TeamsUserAddress>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<TeamsDelivery>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        // Socket Mode leases are held by integrations processes for every tenant's apps.
        model.Entity<SlackSocketLease>().HasQueryFilter(CorfedoQueryFilters.InstallationAccess,
            x => _accessKind == DatabaseAccessKind.System || _accessKind == DatabaseAccessKind.Migration);
        model.Entity<IntegrationPendingInstall>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<IntegrationInstallation>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<IntegrationAccountLink>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<IntegrationLinkRequest>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<IntegrationLinkAttempt>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<IntegrationConversationBinding>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        // Ingress records requests before, or without, resolving a tenant.
        model.Entity<IntegrationInboundRecord>().HasQueryFilter(CorfedoQueryFilters.InstallationAccess,
            x => _accessKind == DatabaseAccessKind.System || _accessKind == DatabaseAccessKind.Migration);
        model.Entity<IntegrationInboundUnanswered>().HasQueryFilter(CorfedoQueryFilters.InstallationAccess,
            x => _accessKind == DatabaseAccessKind.System || _accessKind == DatabaseAccessKind.Migration);
        model.Entity<IntegrationDelivery>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<IntegrationDeliveryUpload>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<SlackDelivery>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<IntegrationSession>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<IntegrationSessionRequest>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<IntegrationInboundReply>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
        model.Entity<IntegrationSend>().HasQueryFilter(CorfedoQueryFilters.TenantIsolation, x => x.TenantId == _tenantId);
    }
}
