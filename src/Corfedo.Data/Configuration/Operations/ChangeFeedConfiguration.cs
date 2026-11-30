using Corfedo.Data.Entities.System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Operations;

public sealed class ChangeFeedConfiguration : IEntityTypeConfiguration<ChangeFeedEntry>
{
    public const int MaximumKeyLength = 128;

    public void Configure(EntityTypeBuilder<ChangeFeedEntry> b)
    {
        b.ToTable("change_feed", "system", t => t.HasCheckConstraint("change_feed_bounds",
            "\"Kind\" BETWEEN 1 AND 20 AND \"Revision\" >= 0 AND (\"Key\" IS NULL OR octet_length(\"Key\") BETWEEN 1 AND 128)"));

        b.HasKey(x => x.Id);

        b.Property(x => x.Id).UseIdentityAlwaysColumn();
        b.Property(x => x.TransactionId).HasColumnType("xid8").HasDefaultValueSql("pg_current_xact_id()")
            .Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
        b.Property(x => x.CreatedAt).HasDefaultValueSql("now()").Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
        b.Property(x => x.Key).HasMaxLength(MaximumKeyLength);

        b.HasIndex(x => x.TransactionId);
        b.HasIndex(x => x.CreatedAt);

        b.Classify(PersistenceClassification.InstallationOperational, appendOnly: true);
    }
}
