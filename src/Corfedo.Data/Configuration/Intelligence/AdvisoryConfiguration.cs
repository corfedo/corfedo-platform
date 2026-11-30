using Corfedo.Data.Entities.Intelligence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Intelligence;

// Public advisory data and the installation's feed checkpoints. No table has a tenant column; all writes come from the
// advisory sync running as a system operation.

public sealed class AdvisoryFeedConfiguration : IEntityTypeConfiguration<AdvisoryFeed>
{
    public void Configure(EntityTypeBuilder<AdvisoryFeed> b)
    {
        b.ToTable("advisory_feeds", "intelligence", t => t.HasCheckConstraint("advisory_feed_values",
            $"{DependencyEvidenceMapping.Ecosystem("Ecosystem")} AND \"ListedCount\" >= 0 AND \"AppliedCount\" >= 0 AND \"PendingCount\" >= 0"
            + " AND \"ExcludedCount\" >= 0 AND \"RejectedCount\" >= 0 AND (\"AppliedThroughNanos\" IS NULL) = (\"AppliedThrough\" IS NULL)"));
        b.HasKey(x => x.Feed);
        b.Property(x => x.Feed).HasMaxLength(64);
        b.Property(x => x.ListingETag).HasMaxLength(256);
        b.Property(x => x.LastError).HasMaxLength(256);
        b.Classify(PersistenceClassification.InstallationOperational);
    }
}

public sealed class AdvisoryFeedEntryConfiguration : IEntityTypeConfiguration<AdvisoryFeedEntry>
{
    public void Configure(EntityTypeBuilder<AdvisoryFeedEntry> b)
    {
        // Applied entries have no code; Excluded and Rejected entries name their reason.
        b.ToTable("advisory_feed_entries", "intelligence", t => t.HasCheckConstraint("advisory_feed_entry_values",
            $"{DependencyEvidenceMapping.Enum<AdvisoryFeedOutcome>("Outcome")} AND (\"Code\" IS NULL) = (\"Outcome\" = {(short)AdvisoryFeedOutcome.Applied})"));
        b.HasKey(x => new { x.Feed, x.OsvId });
        b.HasOne<AdvisoryFeed>().WithMany().HasForeignKey(x => x.Feed).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.OsvId).HasMaxLength(AdvisoryLimits.Id);
        b.Property(x => x.Code).HasMaxLength(64);
        b.Classify(PersistenceClassification.InstallationOperational);
    }
}

public sealed class AdvisoryRecordConfiguration : IEntityTypeConfiguration<AdvisoryRecord>
{
    public void Configure(EntityTypeBuilder<AdvisoryRecord> b)
    {
        b.ToTable("advisory_records", "intelligence", t => t.HasCheckConstraint("advisory_record_values",
            $"{DependencyEvidenceMapping.Enum<AdvisorySource>("Source")} AND {DependencyEvidenceMapping.Enum<AdvisoryClassification>("Classification")}"
            + $" AND {AdvisoryLimits.Severity} AND (\"CvssV3Vector\" IS NULL) = (\"SeverityBasis\" <> {(short)AdvisorySeverityBasis.CvssV3})"));

        b.HasKey(x => x.OsvId);

        b.Property(x => x.OsvId).HasMaxLength(AdvisoryLimits.Id);
        b.Property(x => x.SchemaVersion).HasMaxLength(32);
        b.Property(x => x.Summary).HasMaxLength(1024);
        b.Property(x => x.CvssV3Score).HasPrecision(3, 1);
        b.Property(x => x.CvssV3Vector).HasMaxLength(AdvisoryLimits.Value);

        b.Classify(PersistenceClassification.PublicReference);
    }
}

public sealed class AdvisoryRecordLinkConfiguration : IEntityTypeConfiguration<AdvisoryRecordLink>
{
    public void Configure(EntityTypeBuilder<AdvisoryRecordLink> b)
    {
        b.ToTable("advisory_record_links", "intelligence", t => t.HasCheckConstraint("advisory_record_link_kind", DependencyEvidenceMapping.Enum<AdvisoryLinkKind>("Kind")));
        b.HasKey(x => new { x.OsvId, x.Kind, x.Target });
        AdvisoryLimits.OwnedByRecord(b);
        b.Property(x => x.OsvId).HasMaxLength(AdvisoryLimits.Id);
        b.Property(x => x.Target).HasMaxLength(AdvisoryLimits.Id);
        // Alias regrouping finds the records that claim a token.
        b.HasIndex(x => x.Target).HasFilter($"\"Kind\" = {(short)AdvisoryLinkKind.Alias}")
            .HasDatabaseName("IX_advisory_record_links_alias_target");
        b.Classify(PersistenceClassification.PublicReference);
    }
}

public sealed class AdvisoryAffectedConfiguration : IEntityTypeConfiguration<AdvisoryAffected>
{
    public void Configure(EntityTypeBuilder<AdvisoryAffected> b)
    {
        // A package names its ecosystem; a mapped ecosystem has a canonical name; a suffix belongs to a published ecosystem.
        b.ToTable("advisory_affected", "intelligence", t => t.HasCheckConstraint("advisory_affected_values",
            $"\"AffectedOrdinal\" >= 0 AND {DependencyEvidenceMapping.Optional<DependencyEcosystem>("Ecosystem")}"
            + " AND (\"OsvEcosystem\" IS NULL) = (\"Name\" IS NULL) AND (\"CanonicalName\" IS NULL) = (\"Ecosystem\" IS NULL)"
            + " AND (\"Ecosystem\" IS NULL OR \"Name\" IS NOT NULL) AND (\"EcosystemSuffix\" IS NULL OR \"OsvEcosystem\" IS NOT NULL)"
            + " AND (\"Purl\" IS NULL OR \"Name\" IS NOT NULL)"));

        b.HasKey(x => new { x.OsvId, x.AffectedOrdinal });

        AdvisoryLimits.OwnedByRecord(b);

        b.Property(x => x.OsvId).HasMaxLength(AdvisoryLimits.Id);
        b.Property(x => x.OsvEcosystem).HasMaxLength(256);
        b.Property(x => x.EcosystemSuffix).HasMaxLength(256);
        b.Property(x => x.Name).HasMaxLength(AdvisoryLimits.Value);
        b.Property(x => x.CanonicalName).HasMaxLength(AdvisoryLimits.Value);
        b.Property(x => x.Purl).HasMaxLength(AdvisoryLimits.Url);

        b.HasIndex(x => new { x.Ecosystem, x.CanonicalName });

        b.Classify(PersistenceClassification.PublicReference);
    }
}

public sealed class AdvisoryRangeConfiguration : IEntityTypeConfiguration<AdvisoryRange>
{
    public void Configure(EntityTypeBuilder<AdvisoryRange> b)
    {
        // A repository identifies the commits of a Git range and exists for no other type.
        b.ToTable("advisory_ranges", "intelligence", t => t.HasCheckConstraint("advisory_range_values",
            $"\"RangeOrdinal\" >= 0 AND {DependencyEvidenceMapping.Enum<AdvisoryRangeType>("Type")}"
            + $" AND (\"Repo\" IS NOT NULL) = (\"Type\" = {(short)AdvisoryRangeType.Git})"));
        b.HasKey(x => new { x.OsvId, x.AffectedOrdinal, x.RangeOrdinal });
        b.HasOne<AdvisoryAffected>().WithMany().HasForeignKey(x => new { x.OsvId, x.AffectedOrdinal }).OnDelete(DeleteBehavior.Cascade);
        b.Property(x => x.OsvId).HasMaxLength(AdvisoryLimits.Id);
        b.Property(x => x.Repo).HasMaxLength(AdvisoryLimits.Url);
        b.Classify(PersistenceClassification.PublicReference);
    }
}

public sealed class AdvisoryRangeEventConfiguration : IEntityTypeConfiguration<AdvisoryRangeEvent>
{
    public void Configure(EntityTypeBuilder<AdvisoryRangeEvent> b)
    {
        b.ToTable("advisory_range_events", "intelligence", t => t.HasCheckConstraint("advisory_range_event_values",
            $"\"EventOrdinal\" >= 0 AND {DependencyEvidenceMapping.Enum<AdvisoryEventKind>("Kind")}"));
        b.HasKey(x => new { x.OsvId, x.AffectedOrdinal, x.RangeOrdinal, x.EventOrdinal });
        b.HasOne<AdvisoryRange>().WithMany().HasForeignKey(x => new { x.OsvId, x.AffectedOrdinal, x.RangeOrdinal })
            .OnDelete(DeleteBehavior.Cascade);
        b.Property(x => x.OsvId).HasMaxLength(AdvisoryLimits.Id);
        b.Property(x => x.Value).HasMaxLength(AdvisoryLimits.Value);
        b.Classify(PersistenceClassification.PublicReference);
    }
}

public sealed class AdvisorySeverityEntryConfiguration : IEntityTypeConfiguration<AdvisorySeverityEntry>
{
    public void Configure(EntityTypeBuilder<AdvisorySeverityEntry> b)
    {
        // The type text is kept exactly for types outside the schema list.
        b.ToTable("advisory_severities", "intelligence", t => t.HasCheckConstraint("advisory_severity_values",
            $"\"SeverityOrdinal\" >= 0 AND (\"AffectedOrdinal\" IS NULL OR \"AffectedOrdinal\" >= 0) AND {DependencyEvidenceMapping.Enum<AdvisorySeverityType>("Type")}"
            + $" AND (\"TypeText\" IS NOT NULL) = (\"Type\" = {(short)AdvisorySeverityType.Other})"));

        b.HasKey(x => new { x.OsvId, x.SeverityOrdinal });

        AdvisoryLimits.OwnedByRecord(b);

        b.Property(x => x.OsvId).HasMaxLength(AdvisoryLimits.Id);
        b.Property(x => x.TypeText).HasMaxLength(64);
        b.Property(x => x.Score).HasMaxLength(AdvisoryLimits.Value);
        b.Property(x => x.Source).HasMaxLength(64);

        b.Classify(PersistenceClassification.PublicReference);
    }
}

public sealed class AdvisoryReferenceConfiguration : IEntityTypeConfiguration<AdvisoryReference>
{
    public void Configure(EntityTypeBuilder<AdvisoryReference> b)
    {
        b.ToTable("advisory_references", "intelligence", t => t.HasCheckConstraint("advisory_reference_values",
            $"\"ReferenceOrdinal\" >= 0 AND {DependencyEvidenceMapping.Enum<AdvisoryReferenceType>("Type")}"));
        b.HasKey(x => new { x.OsvId, x.ReferenceOrdinal });
        AdvisoryLimits.OwnedByRecord(b);
        b.Property(x => x.OsvId).HasMaxLength(AdvisoryLimits.Id);
        b.Property(x => x.Url).HasMaxLength(AdvisoryLimits.Url);
        b.Classify(PersistenceClassification.PublicReference);
    }
}

public sealed class AdvisoryCweConfiguration : IEntityTypeConfiguration<AdvisoryCwe>
{
    public void Configure(EntityTypeBuilder<AdvisoryCwe> b)
    {
        b.ToTable("advisory_cwes", "intelligence", t => t.HasCheckConstraint("advisory_cwe_id", "\"CweId\" ~ '^CWE-[0-9]+$'"));
        b.HasKey(x => new { x.OsvId, x.CweId });
        AdvisoryLimits.OwnedByRecord(b);
        b.Property(x => x.OsvId).HasMaxLength(AdvisoryLimits.Id);
        b.Property(x => x.CweId).HasMaxLength(32);
        b.Classify(PersistenceClassification.PublicReference);
    }
}

public sealed class AdvisoryGroupConfiguration : IEntityTypeConfiguration<AdvisoryGroup>
{
    public const string RevisionSequence = "advisory_group_revisions";

    public void Configure(EntityTypeBuilder<AdvisoryGroup> b)
    {
        // A merged group names its survivor and no other group does; the severity combination is the record rule, and only
        // a group without any severity names no member for it.
        b.ToTable("advisory_groups", "intelligence", t => t.HasCheckConstraint("advisory_group_values",
            $"{DependencyEvidenceMapping.Enum<AdvisoryGroupState>("State")} AND {DependencyEvidenceMapping.Enum<AdvisoryClassification>("Classification")}"
            + $" AND (\"MergedIntoGroupId\" IS NOT NULL) = (\"State\" = {(short)AdvisoryGroupState.Merged}) AND {AdvisoryLimits.Severity}"
            + $" AND (\"SeverityOsvId\" IS NULL) = (\"SeverityBasis\" = {(short)AdvisorySeverityBasis.Absent})"));

        b.HasKey(x => x.GroupId);

        b.Property(x => x.GroupId).UseSequence("advisory_group_ids", "intelligence");

        b.Metadata.Model.AddSequence(RevisionSequence, "intelligence");

        b.HasOne<AdvisoryGroup>().WithMany().HasForeignKey(x => x.MergedIntoGroupId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AdvisoryGroup>().WithMany().HasForeignKey(x => x.SplitFromGroupId).OnDelete(DeleteBehavior.Restrict);

        b.HasIndex(x => x.MergedIntoGroupId).HasFilter("\"MergedIntoGroupId\" IS NOT NULL");
        b.HasIndex(x => x.SplitFromGroupId).HasFilter("\"SplitFromGroupId\" IS NOT NULL");

        b.Property(x => x.DisplayId).HasMaxLength(AdvisoryLimits.Id);
        b.Property(x => x.SeverityOsvId).HasMaxLength(AdvisoryLimits.Id);
        b.Property(x => x.CvssV3Score).HasPrecision(3, 1);

        b.Classify(PersistenceClassification.PublicReference);
    }
}

public sealed class AdvisoryGroupMemberConfiguration : IEntityTypeConfiguration<AdvisoryGroupMember>
{
    public void Configure(EntityTypeBuilder<AdvisoryGroupMember> b)
    {
        b.ToTable("advisory_group_members", "intelligence");
        b.HasKey(x => x.Token);
        b.HasOne<AdvisoryGroup>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.Token).HasMaxLength(AdvisoryLimits.Id);
        b.Classify(PersistenceClassification.PublicReference);
        // Migration AdvisoryTokenSearch adds "IX_advisory_group_members_token_search" on (upper("Token") COLLATE "C") for
        // case-insensitive exact and prefix search; EF does not model expression indexes.
    }
}

internal static class AdvisoryLimits
{
    public const int Id = 128;
    public const int Value = 1024;
    public const int Url = 2048;

    // Severity combinations. CvssV3: score, rating and the matching band, with the rating as severity. DatabaseLabel: the
    // label as severity and no CVSS values. NotCalculated and Absent: no CVSS values and no label. A label may stand beside
    // a CVSS rating, which it never replaces.
    public static string Severity { get; } =
        $"{DependencyEvidenceMapping.Enum<AdvisorySeverity>("Severity")} AND {DependencyEvidenceMapping.Enum<AdvisorySeverityBasis>("SeverityBasis")}"
        + $" AND {DependencyEvidenceMapping.Optional<DatabaseSeverity>("DatabaseSeverity")} AND \"DatabaseSeverity\" IS DISTINCT FROM 0"
        + $" AND (\"CvssV3Score\" IS NULL) = (\"CvssRating\" IS NULL) AND (\"CvssV3Score\" IS NULL) = (\"SeverityBasis\" <> {(short)AdvisorySeverityBasis.CvssV3})"
        + " AND (\"CvssV3Score\" IS NULL OR (\"CvssV3Score\" BETWEEN 0 AND 10 AND \"CvssRating\" = CASE WHEN \"CvssV3Score\" = 0 THEN 0"
        + " WHEN \"CvssV3Score\" < 4 THEN 1 WHEN \"CvssV3Score\" < 7 THEN 2 WHEN \"CvssV3Score\" < 9 THEN 3 ELSE 4 END AND \"Severity\" = \"CvssRating\"))"
        + $" AND (\"SeverityBasis\" <> {(short)AdvisorySeverityBasis.DatabaseLabel} OR (\"DatabaseSeverity\" IS NOT NULL AND \"Severity\" = \"DatabaseSeverity\"))"
        + $" AND (\"SeverityBasis\" <> {(short)AdvisorySeverityBasis.NotCalculated} OR (\"DatabaseSeverity\" IS NULL AND \"Severity\" = {(short)AdvisorySeverity.NotCalculated}))"
        + $" AND (\"SeverityBasis\" <> {(short)AdvisorySeverityBasis.Absent} OR (\"DatabaseSeverity\" IS NULL AND \"Severity\" = {(short)AdvisorySeverity.Unknown}))";

    // Child rows belong to their record and are replaced with it.
    public static void OwnedByRecord<TEntity>(EntityTypeBuilder<TEntity> b) where TEntity : class =>
        b.HasOne<AdvisoryRecord>().WithMany().HasForeignKey("OsvId").OnDelete(DeleteBehavior.Cascade);
}
