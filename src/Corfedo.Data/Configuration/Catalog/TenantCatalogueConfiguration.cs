using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Catalog;

public sealed class TenantCatalogueConfiguration : IEntityTypeConfiguration<TenantCatalogueState>
{
    public void Configure(EntityTypeBuilder<TenantCatalogueState> b)
    {
        b.ToTable("tenant_catalogue", "catalog", table => table.HasCheckConstraint("tenant_catalogue_revision", "\"Revision\" > 0"));
        b.HasKey(x => x.TenantId);
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.Revision).IsConcurrencyToken();
        b.Classify(PersistenceClassification.TenantOwned);
    }
}
