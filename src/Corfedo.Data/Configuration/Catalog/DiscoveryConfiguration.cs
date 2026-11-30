using Corfedo.Data.Entities.Catalog;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Catalog;

public sealed class DiscoveryConfiguration : IEntityTypeConfiguration<DiscoveryRule>, IEntityTypeConfiguration<DiscoveryRun>, IEntityTypeConfiguration<DiscoveryLink>,
    IEntityTypeConfiguration<DiscoveryRuleEntry>, IEntityTypeConfiguration<ChangeCheckRun>
{
    public void Configure(EntityTypeBuilder<ChangeCheckRun> b)
    {
        b.ToTable("change_check_runs", "catalog", t => t.HasCheckConstraint("change_check_run_state",
            "\"ConnectionRevision\" > 0 AND \"State\" BETWEEN 0 AND 2 AND \"Trigger\" BETWEEN 0 AND 1 AND (\"Trigger\" = 1) = (\"RequestedBy\" IS NOT NULL)"
            + " AND \"LastRepositoryId\" >= 0 AND \"RepositoriesChecked\" >= 0 AND \"RepositoriesChanged\" BETWEEN 0 AND \"RepositoriesChecked\""
            + " AND \"BuildsRequested\" BETWEEN 0 AND \"RepositoriesChecked\" AND \"RepositoriesFailed\" BETWEEN 0 AND \"RepositoriesChecked\""
            + " AND (\"State\" = 0) = (\"CompletedAt\" IS NULL) AND (\"FailureCategory\" IS NULL OR \"FailureCategory\" BETWEEN 0 AND 6)"));
        b.HasKey(x => x.RunId); b.HasAlternateKey(x => new { x.TenantId, x.RunId });
        // One active check per connection; requests while it runs follow it.
        b.HasIndex(x => new { x.TenantId, x.ForgeConnectionId }).IsUnique().HasFilter("\"State\" = 0");
        b.HasIndex(x => new { x.TenantId, x.ForgeConnectionId, x.StartedAt });
        b.Property(x => x.ForgeConnectionId).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.StartedAt).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.LastRepositoryId).IsConcurrencyToken();
        b.HasOne<ForgeConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.ForgeConnectionId })
            .HasPrincipalKey(x => new { x.TenantId, x.ForgeConnectionId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<DiscoveryRule> b)
    {
        b.ToTable("discovery_rules", "catalog", t =>
        {
            t.HasCheckConstraint("discovery_rule_revision",
                "\"Revision\" > 0 AND \"RunGeneration\" >= 0 AND (\"ListSize\" IS NULL OR \"ListSize\" BETWEEN 1 AND 1000 AND \"Owner\" IS NULL)");
            t.HasCheckConstraint("discovery_rule_patterns", "cardinality(\"Include\") <= 20 AND cardinality(\"Exclude\") <= 20"
                + " AND (\"ListSize\" IS NULL OR cardinality(\"Include\") = 0 AND cardinality(\"Exclude\") = 0)");
        });
        b.HasKey(x => x.RuleId); b.HasAlternateKey(x => new { x.TenantId, x.RuleId });
        b.Property(x => x.Name).HasMaxLength(200); b.Property(x => x.Owner).HasMaxLength(256);
        b.Property(x => x.Revision).IsConcurrencyToken();
        b.Property(x => x.RunGeneration).IsConcurrencyToken();
        b.Property(x => x.ForgeConnectionId).HasAnnotation(PersistencePolicy.Immutable, true);
        b.HasOne<ForgeConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.ForgeConnectionId })
            .HasPrincipalKey(x => new { x.TenantId, x.ForgeConnectionId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<DiscoveryRun> b)
    {
        b.ToTable("discovery_runs", "catalog", t => t.HasCheckConstraint("discovery_run_state",
            "\"RuleRevision\" > 0 AND \"ConnectionRevision\" > 0 AND \"Generation\" > 0 AND \"NextPage\" BETWEEN 1 AND 1001 AND \"State\" BETWEEN 0 AND 3 AND \"Trigger\" BETWEEN 0 AND 1 AND (\"Trigger\" = 1) = (\"RequestedBy\" IS NOT NULL) AND \"RepositoriesSeen\" BETWEEN 0 AND 100000 AND \"RepositoriesSelected\" BETWEEN 0 AND \"RepositoriesSeen\""
            + " AND \"RepositoriesAdded\" BETWEEN 0 AND \"RepositoriesSelected\" AND \"RepositoriesNoLongerMatched\" >= 0 AND \"RepositoriesUnavailable\" >= 0"
            + " AND (\"FailureCategory\" IS NULL) = (\"FailedAt\" IS NULL) AND (\"FailureCategory\" IS NULL OR \"FailureCategory\" BETWEEN 0 AND 6)"));
        b.HasKey(x => x.RunId); b.HasAlternateKey(x => new { x.TenantId, x.RuleId, x.RunId });
        b.HasIndex(x => new { x.TenantId, x.RuleId, x.Generation }).IsUnique();
        // One active run per rule; requests while it runs follow it.
        b.HasIndex(x => new { x.TenantId, x.RuleId }).IsUnique().HasFilter("\"State\" = 0").HasDatabaseName("IX_discovery_runs_active");
        b.HasIndex(x => new { x.TenantId, x.StartedAt });
        b.Property(x => x.Generation).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.RuleId).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.RuleRevision).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.ConnectionRevision).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.StartedAt).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.NextPage).IsConcurrencyToken();
        b.Property(x => x.ProviderCursor).HasMaxLength(4096);
        b.HasOne<DiscoveryRule>().WithMany().HasForeignKey(x => new { x.TenantId, x.RuleId })
            .HasPrincipalKey(x => new { x.TenantId, x.RuleId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<DiscoveryLink> b)
    {
        b.ToTable("discovery_links", "catalog"); b.HasKey(x => new { x.TenantId, x.RuleId, x.RepositoryId });
        b.HasOne<Repository>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId })
            .HasPrincipalKey(x => new { x.TenantId, x.RepositoryId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<DiscoveryRun>().WithMany().HasForeignKey(x => new { x.TenantId, x.RuleId, x.LastSeenRunId })
            .HasPrincipalKey(x => new { x.TenantId, x.RuleId, x.RunId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<DiscoveryRuleEntry> b)
    {
        b.ToTable("discovery_rule_entries", "catalog", t => t.HasCheckConstraint("discovery_rule_entry_state",
            "\"Position\" BETWEEN 0 AND 999 AND octet_length(\"Name\") BETWEEN 3 AND 512 AND (\"Outcome\" IS NULL OR \"Outcome\" BETWEEN 0 AND 5)"
            + " AND (\"Outcome\" IS NULL) = (\"CheckedAt\" IS NULL) AND (\"RepositoryId\" IS NULL OR \"Outcome\" IN (0, 1))"));
        b.HasKey(x => new { x.TenantId, x.RuleId, x.Position });
        b.Property(x => x.Name).HasMaxLength(512);
        b.HasOne<DiscoveryRule>().WithMany().HasForeignKey(x => new { x.TenantId, x.RuleId })
            .HasPrincipalKey(x => new { x.TenantId, x.RuleId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Repository>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId })
            .HasPrincipalKey(x => new { x.TenantId, x.RepositoryId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
}
