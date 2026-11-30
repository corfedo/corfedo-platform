using Corfedo.Data.Entities.System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Operations;

public sealed class SharedStorageClaimConfiguration : IEntityTypeConfiguration<SharedStorageClaim>
{
    public void Configure(EntityTypeBuilder<SharedStorageClaim> b)
    {
        b.ToTable("shared_storage", "system", t => t.HasCheckConstraint("shared_storage_claim", """
            "Id" = 1 AND "Identity" <> '00000000-0000-0000-0000-000000000000'::uuid AND octet_length("Location") BETWEEN 1 AND 4096
            AND (("Driver" = 'Disk' AND "Endpoint" IS NULL AND "Prefix" = '') OR ("Driver" = 'S3' AND "Endpoint" IS NOT NULL AND octet_length("Endpoint") BETWEEN 1 AND 2048))
            AND ("ActivatedAt" IS NULL OR "ActivatedAt" >= "ClaimedAt")
            """));

        b.HasKey(x => x.Id);

        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Driver).HasMaxLength(8);
        b.Property(x => x.Endpoint).HasMaxLength(2048);
        b.Property(x => x.Location).HasMaxLength(4096);
        b.Property(x => x.Prefix).HasMaxLength(512);

        b.Classify(PersistenceClassification.InstallationOperational);
    }
}
