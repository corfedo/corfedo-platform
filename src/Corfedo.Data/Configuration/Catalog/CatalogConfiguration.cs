using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Secrets;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Catalog;

public sealed class CatalogConfiguration : IEntityTypeConfiguration<Repository>, IEntityTypeConfiguration<ForgeConnection>,
    IEntityTypeConfiguration<RepositoryConnection>, IEntityTypeConfiguration<RepositoryIndexConfiguration>,
    IEntityTypeConfiguration<RepositoryActorGrant>, IEntityTypeConfiguration<RepositoryGroupGrant>,
    IEntityTypeConfiguration<SavedRepositoryContext>, IEntityTypeConfiguration<SavedContextRepository>, IEntityTypeConfiguration<ForgeThrottle>
{
    public void Configure(EntityTypeBuilder<ForgeThrottle> b)
    {
        b.ToTable("forge_throttles", "catalog", t => t.HasCheckConstraint("forge_throttle_state",
            "octet_length(\"BudgetScope\") BETWEEN 1 AND 600 AND octet_length(\"Bucket\") BETWEEN 1 AND 64 AND (\"Remaining\" IS NULL OR \"Remaining\" >= 0)"
            + " AND (\"Limit\" IS NULL OR \"Limit\" >= 0)"));
        b.HasKey(x => new { x.BudgetScope, x.Bucket });
        b.Property(x => x.BudgetScope).HasMaxLength(600); b.Property(x => x.Bucket).HasMaxLength(64);
        b.Classify(PersistenceClassification.InstallationOperational);
    }
    public void Configure(EntityTypeBuilder<Repository> b)
    {
        b.ToTable("repositories", "catalog", t =>
        {
            t.HasCheckConstraint("repository_identity", "\"RepositoryId\" > 0 AND \"Provider\" BETWEEN 0 AND 7 AND octet_length(\"ForgeOrigin\") BETWEEN 1 AND 512 AND octet_length(\"ExternalRepositoryId\") BETWEEN 1 AND 256");
            t.HasCheckConstraint("repository_global_id", "\"ExternalGlobalId\" IS NULL OR octet_length(\"ExternalGlobalId\") BETWEEN 1 AND 256");
            t.HasCheckConstraint("repository_state", "\"Lifecycle\" BETWEEN 0 AND 2 AND \"Visibility\" BETWEEN 0 AND 1 AND \"DesiredGeneration\" >= 0 AND \"Revision\" > 0");
            t.HasCheckConstraint("repository_change_check", "(\"LastSeenCommit\" IS NULL OR \"LastSeenCommit\" ~ '^([0-9a-f]{40}|[0-9a-f]{64})$')"
                + " AND (\"LastCheckFailure\" IS NULL) = (\"LastCheckFailedAt\" IS NULL) AND (\"LastCheckFailure\" IS NULL OR \"LastCheckFailure\" BETWEEN 0 AND 6)");
        });
        b.HasKey(x => x.RepositoryId); b.Property(x => x.RepositoryId).UseIdentityAlwaysColumn();
        b.HasAlternateKey(x => new { x.TenantId, x.RepositoryId });
        b.HasIndex(x => new { x.TenantId, x.Provider, x.ForgeOrigin, x.ExternalRepositoryId }).IsUnique();
        b.Property(x => x.Provider).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.ForgeOrigin).HasMaxLength(512).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.ExternalRepositoryId).HasMaxLength(256).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.ExternalGlobalId).HasMaxLength(256);
        b.Property(x => x.CurrentName).HasMaxLength(512); b.Property(x => x.CloneUrl).HasMaxLength(2048); b.Property(x => x.LastSeenCommit).HasMaxLength(64);
        b.Property(x => x.Revision).IsConcurrencyToken();
        var gone = b.Property(x => x.GoneSince).Metadata;
        gone.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore); gone.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<ForgeConnection> b)
    {
        b.ToTable("forge_connections", "catalog", t =>
        {
            t.HasCheckConstraint("forge_connection_state", "\"Provider\" BETWEEN 0 AND 7 AND \"Revision\" > 0 AND octet_length(\"ForgeOrigin\") BETWEEN 1 AND 512 AND \"CredentialKind\" BETWEEN 0 AND 6");
            t.HasCheckConstraint("forge_connection_error", "\"LastErrorCategory\" IS NULL OR (\"LastErrorCategory\" BETWEEN 0 AND 6 AND \"LastErrorAt\" IS NOT NULL)");
            t.HasCheckConstraint("forge_connection_sync", "octet_length(\"BudgetScope\") BETWEEN 1 AND 600"
                + " AND (\"ChangeCheckMinutes\" IS NULL OR \"ChangeCheckMinutes\" IN (15, 60, 360, 1440))"
                + " AND (\"DiscoveryMinutes\" IS NULL OR \"DiscoveryMinutes\" IN (60, 360, 1440)) AND (\"LastSyncSlice\" IS NULL OR \"LastSyncSlice\" BETWEEN 0 AND 1)"
                + " AND (\"LastSyncTrigger\" IS NULL OR \"LastSyncTrigger\" BETWEEN 0 AND 1) AND (\"RevisionResolution\" IS NULL OR \"RevisionResolution\" BETWEEN 0 AND 1)");
        });
        b.HasIndex(x => x.BudgetScope);
        b.Property(x => x.BudgetScope).HasMaxLength(600);
        b.HasKey(x => x.ForgeConnectionId); b.HasAlternateKey(x => new { x.TenantId, x.ForgeConnectionId });
        b.Property(x => x.Provider).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.ForgeOrigin).HasMaxLength(512).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.Name).HasMaxLength(200); b.Property(x => x.Revision).IsConcurrencyToken();
        b.Property(x => x.CredentialKind).HasAnnotation(PersistencePolicy.Immutable, true);
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<SecretEnvelope>().WithMany().HasForeignKey(x => new { x.TenantId, x.CredentialRef })
            .HasPrincipalKey(x => new { x.TenantId, x.SecretId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<RepositoryConnection> b)
    {
        b.ToTable("repository_connections", "catalog", t => t.HasCheckConstraint("repository_connection_priority", "\"Priority\" BETWEEN 0 AND 1000"));
        b.HasKey(x => new { x.TenantId, x.RepositoryId, x.ForgeConnectionId });
        b.HasOne<Repository>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId })
            .HasPrincipalKey(x => new { x.TenantId, x.RepositoryId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ForgeConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.ForgeConnectionId })
            .HasPrincipalKey(x => new { x.TenantId, x.ForgeConnectionId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<RepositoryIndexConfiguration> b)
    {
        b.ToTable("index_configuration", "catalog", t => t.HasCheckConstraint("index_configuration_state", "\"Revision\" > 0 AND octet_length(\"SettingsHash\") = 32"));
        b.HasKey(x => new { x.TenantId, x.RepositoryId }); b.Property(x => x.RefSelector).HasMaxLength(1024);
        b.Property(x => x.Revision).IsConcurrencyToken(); b.ComplexProperty(x => x.Settings, s => s.ToJson());
        b.HasOne<Repository>().WithOne().HasForeignKey<RepositoryIndexConfiguration>(x => new { x.TenantId, x.RepositoryId })
            .HasPrincipalKey<Repository>(x => new { x.TenantId, x.RepositoryId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<RepositoryActorGrant> b)
    {
        b.ToTable("repository_actor_grants", "identity", t => t.HasCheckConstraint("repository_actor_role", "\"Role\" IN (0, 1, 2, 3, 4)"));
        b.HasKey(x => new { x.TenantId, x.RepositoryId, x.ActorId, x.Role });
        b.HasOne<Repository>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId })
            .HasPrincipalKey(x => new { x.TenantId, x.RepositoryId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<TenantMembership>().WithMany().HasForeignKey(x => new { x.TenantId, x.ActorId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<RepositoryGroupGrant> b)
    {
        b.ToTable("repository_group_grants", "identity", t => t.HasCheckConstraint("repository_group_role", "\"Role\" IN (0, 1, 2, 3, 4)"));
        b.HasKey(x => new { x.TenantId, x.RepositoryId, x.GroupId, x.Role });
        b.HasOne<Repository>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId })
            .HasPrincipalKey(x => new { x.TenantId, x.RepositoryId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Group>().WithMany().HasForeignKey(x => new { x.TenantId, x.GroupId })
            .HasPrincipalKey(x => new { x.TenantId, x.GroupId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<SavedRepositoryContext> b)
    {
        b.ToTable("saved_contexts", "catalog", t =>
        {
            t.HasCheckConstraint("saved_context_revision", "\"Revision\" > 0");
            t.HasCheckConstraint("saved_context_text", "char_length(\"Name\") BETWEEN 1 AND 200 AND char_length(\"Description\") BETWEEN 1 AND 500");
        });
        b.HasKey(x => x.ContextId); b.HasAlternateKey(x => new { x.TenantId, x.ContextId });
        // Names resolve case-insensitively. Migration SavedContextOwners adds the unique indexes on ("TenantId", "ActorId", lower("Name"))
        // WHERE "ActorId" IS NOT NULL and on ("TenantId", lower("Name")) WHERE "ActorId" IS NULL, so each owner holds one context per name.
        b.Property(x => x.Name).HasMaxLength(SavedRepositoryContext.MaximumNameLength);
        b.Property(x => x.Description).HasMaxLength(SavedRepositoryContext.MaximumDescriptionLength);
        b.Property(x => x.Revision).IsConcurrencyToken();
        b.Property(x => x.ActorId).HasAnnotation(PersistencePolicy.Immutable, true);
        b.HasOne<TenantMembership>().WithMany().HasForeignKey(x => new { x.TenantId, x.ActorId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<SavedContextRepository> b)
    {
        b.ToTable("saved_context_repositories", "catalog"); b.HasKey(x => new { x.TenantId, x.ContextId, x.RepositoryId });
        b.HasOne<SavedRepositoryContext>().WithMany().HasForeignKey(x => new { x.TenantId, x.ContextId })
            .HasPrincipalKey(x => new { x.TenantId, x.ContextId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Repository>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId })
            .HasPrincipalKey(x => new { x.TenantId, x.RepositoryId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
}
