using Corfedo.Data.Configuration.Intelligence;
using Corfedo.Data.Entities.Weaknesses;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Weaknesses;

// MITRE's public CWE list and the installation's import checkpoint. No table has a tenant column; all writes come from the
// catalogue import running as a system operation.

public sealed class WeaknessCatalogueConfiguration : IEntityTypeConfiguration<WeaknessCatalogue>
{
    public void Configure(EntityTypeBuilder<WeaknessCatalogue> b)
    {
        b.ToTable("catalogues", "weaknesses", t => t.HasCheckConstraint("weakness_catalogue_values",
            "\"EntryCount\" >= 0 AND (\"Version\" IS NULL) = (\"EntryCount\" = 0)"));
        b.HasKey(x => x.Source);
        b.Property(x => x.Source).HasMaxLength(32);
        b.Property(x => x.Version).HasMaxLength(32);
        b.Property(x => x.LastModified).HasMaxLength(64);
        b.Property(x => x.LastError).HasMaxLength(256);
        b.Classify(PersistenceClassification.InstallationOperational);
    }
}

public sealed class WeaknessEntryConfiguration : IEntityTypeConfiguration<WeaknessEntry>
{
    public void Configure(EntityTypeBuilder<WeaknessEntry> b)
    {
        b.ToTable("entries", "weaknesses", t => t.HasCheckConstraint("weakness_entry_values",
            $"{DependencyEvidenceMapping.Enum<WeaknessKind>("Kind")} AND {DependencyEvidenceMapping.Enum<WeaknessStatus>("Status")}"));
        b.HasKey(x => x.CweId);
        b.Property(x => x.CweId).HasMaxLength(32);
        b.Property(x => x.Name).HasMaxLength(512);
        b.Property(x => x.Summary).HasMaxLength(WeaknessLimits.Summary);
        b.Classify(PersistenceClassification.PublicReference);
    }
}

public static class WeaknessLimits
{
    public const int Summary = 4000;
}
