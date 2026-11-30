using Corfedo.Data.Entities.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Identity;

public sealed class IdentityConfiguration : IEntityTypeConfiguration<Tenant>, IEntityTypeConfiguration<TenantSlug>, IEntityTypeConfiguration<Actor>,
    IEntityTypeConfiguration<TenantMembership>, IEntityTypeConfiguration<ServiceAccount>, IEntityTypeConfiguration<Group>, IEntityTypeConfiguration<GroupMember>, IEntityTypeConfiguration<GroupClaimValue>,
    IEntityTypeConfiguration<TenantAccessState>, IEntityTypeConfiguration<TenantSettingsState>, IEntityTypeConfiguration<TenantNetworkPolicy>
{
    public void Configure(EntityTypeBuilder<Tenant> b)
    {
        b.ToTable("tenants", "identity", t =>
        {
            t.HasCheckConstraint("tenant_base_repository_role", "\"BaseRepositoryRole\" IN (0, 1)");
            t.HasCheckConstraint("tenant_slug_format", SlugFormat);
        });
        b.HasKey(x => x.TenantId);
        b.Property(x => x.Name).HasMaxLength(200);
        b.Property(x => x.Slug).HasMaxLength(40);
        b.HasIndex(x => x.Slug).IsUnique();
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<TenantSettingsState> b)
    {
        b.ToTable("tenant_settings", "identity", t =>
        {
            t.HasCheckConstraint("tenant_settings_revision_nonnegative", "\"Revision\" >= 0");
            t.HasCheckConstraint("tenant_settings_search_diagnostics", "\"SearchDiagnostics\" IN (0, 1, 2)");
        });
        b.HasKey(x => x.TenantId);
        b.Property(x => x.Revision).HasDefaultValue(0L);
        b.Property(x => x.SearchDiagnostics).HasDefaultValue(SearchDiagnosticsVisibility.Administrators).HasSentinel((SearchDiagnosticsVisibility)(-1));
        b.Property(x => x.ShowNetworkAddresses).HasDefaultValue(false);
        b.Property(x => x.MaskCredentials).HasDefaultValue(true).HasSentinel(true);
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<TenantNetworkPolicy> b)
    {
        b.ToTable("tenant_network_policies", "identity", t =>
        {
            t.HasCheckConstraint("tenant_network_policy_revision_positive", "\"Revision\" > 0");
            t.HasCheckConstraint("tenant_network_policy_networks", "cardinality(\"AllowedNetworks\") BETWEEN 1 AND 256");
        });
        b.HasKey(x => x.TenantId);
        b.Property(x => x.AllowedNetworks).HasColumnType("cidr[]");
        b.Property(x => x.Revision).IsConcurrencyToken();
        b.HasOne<Tenant>().WithOne().HasForeignKey<TenantNetworkPolicy>(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<TenantSlug> b)
    {
        b.ToTable("tenant_slugs", "identity", t => t.HasCheckConstraint("tenant_slug_alias_format", SlugFormat));
        b.HasKey(x => x.Slug);
        b.Property(x => x.Slug).HasMaxLength(40);
        b.HasIndex(x => x.TenantId);
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned, appendOnly: true);
    }
    // The format of TenantSlugs in Corfedo.Contracts: a DNS label of 2–40 lowercase letters, digits and single hyphens.
    private const string SlugFormat = "\"Slug\" ~ '^[a-z0-9](?:[a-z0-9-]{0,38}[a-z0-9])$' AND \"Slug\" NOT LIKE '%--%'";
    public void Configure(EntityTypeBuilder<Actor> b)
    {
        b.ToTable("actors", "identity", t => t.HasCheckConstraint("actor_security_revision_positive", "\"SecurityRevision\" > 0"));
        b.HasKey(x => x.ActorId); b.Property(x => x.SecurityRevision).IsConcurrencyToken();
        b.Property(x => x.Kind).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Classify(PersistenceClassification.InstallationIdentity);
    }
    public void Configure(EntityTypeBuilder<TenantMembership> b)
    {
        b.ToTable("memberships", "identity", t => t.HasCheckConstraint("member_api_key_policy", "\"PersonalApiKeys\" IN (0, 1, 2)")); b.HasKey(x => new { x.TenantId, x.ActorId });
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Actor>().WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.Restrict);
        // Migration DirectoryNames adds the name-ordered index on ("TenantId", lower("DisplayName") COLLATE "C", "ActorId").
        b.Property(x => x.DisplayName).HasMaxLength(200);
        b.Property(x => x.CredentialRevision).HasDefaultValue(1L);
        b.HasOne<SignInConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.LastSignInConnectionId })
            .HasPrincipalKey(x => new { x.TenantId, x.ConnectionId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ScimDirectory>().WithMany().HasForeignKey(x => new { x.TenantId, x.SourceDirectoryId })
            .HasPrincipalKey(x => new { x.TenantId, x.DirectoryId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<ServiceAccount> b)
    {
        b.ToTable("service_accounts", "identity", t =>
        {
            t.HasCheckConstraint("service_account_name", "char_length(\"Name\") BETWEEN 1 AND 100");
            t.HasCheckConstraint("service_account_revision_positive", "\"Revision\" > 0");
        });
        b.HasKey(x => x.ActorId);
        b.Property(x => x.Name).HasMaxLength(100);
        b.Property(x => x.Description).HasMaxLength(500);
        b.HasOne<Actor>().WithOne().HasForeignKey<ServiceAccount>(x => x.ActorId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<TenantMembership>().WithOne().HasForeignKey<ServiceAccount>(x => new { x.TenantId, x.ActorId }).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.CreatedByActorId).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.CreatedAt).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.Revision).IsConcurrencyToken();
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<Group> b)
    {
        b.ToTable("groups", "identity", t =>
        {
            t.HasCheckConstraint("group_source", "\"SourceKind\" IN (0, 1, 2) AND (\"SourceKind\" = 1) = (\"SourceConnectionId\" IS NOT NULL)"
                + " AND (\"SourceKind\" = 2) = (\"SourceDirectoryId\" IS NOT NULL) AND (\"SourceKind\" = 2 OR \"ExternalId\" IS NULL)");
            t.HasCheckConstraint("group_external_id_bounded", "octet_length(\"ExternalId\") BETWEEN 1 AND 512");
        });
        b.HasKey(x => x.GroupId);
        b.HasAlternateKey(x => new { x.TenantId, x.GroupId });
        // Migration OidcGroupClaims adds the unique constraint on ("TenantId", "GroupId", "SourceKind") that the claim values' foreign key targets;
        // EF Core cannot change a key property, and a source change changes "SourceKind".
        b.HasOne<SignInConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.SourceConnectionId })
            .HasPrincipalKey(x => new { x.TenantId, x.ConnectionId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ScimDirectory>().WithMany().HasForeignKey(x => new { x.TenantId, x.SourceDirectoryId })
            .HasPrincipalKey(x => new { x.TenantId, x.DirectoryId }).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.ExternalId).HasMaxLength(512);
        b.Property(x => x.Name).HasMaxLength(200);
        b.Property(x => x.NameKey).HasMaxLength(200);
        b.HasIndex(x => new { x.TenantId, x.NameKey }).IsUnique().HasFilter("NOT \"IsDeleted\"");
        b.Property(x => x.Description).HasMaxLength(500);
        b.Property(x => x.Revision).IsConcurrencyToken();
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<GroupMember> b)
    {
        b.ToTable("group_members", "identity"); b.HasKey(x => new { x.TenantId, x.GroupId, x.ActorId });
        b.HasOne(x => x.Group).WithMany().HasForeignKey(x => new { x.TenantId, x.GroupId })
            .HasPrincipalKey(x => new { x.TenantId, x.GroupId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<TenantMembership>().WithMany().HasForeignKey(x => new { x.TenantId, x.ActorId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<GroupClaimValue> b)
    {
        b.ToTable("group_claim_values", "identity", t =>
        {
            t.HasCheckConstraint("group_claim_value_source", "\"SourceKind\" = 1");
            t.HasCheckConstraint("group_claim_value_bounded", "octet_length(\"ClaimValue\") BETWEEN 1 AND 1024");
        });
        b.HasKey(x => new { x.TenantId, x.GroupId, x.ClaimValue });
        b.Property(x => x.ClaimValue).HasMaxLength(1024);
        // Migration OidcGroupClaims adds the foreign key ("TenantId", "GroupId", "SourceKind") to the group with NO ACTION, which keeps values on
        // claims groups: a source change deletes the values before it changes the group's source.
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<TenantAccessState> b)
    {
        b.ToTable("tenant_access", "identity", t => t.HasCheckConstraint("tenant_access_revision_positive", "\"Revision\" > 0"));
        b.HasKey(x => x.TenantId); b.Property(x => x.Revision).IsConcurrencyToken();
        b.HasOne<Tenant>().WithOne().HasForeignKey<TenantAccessState>(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
}
