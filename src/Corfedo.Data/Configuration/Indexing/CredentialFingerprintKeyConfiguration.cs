using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Secrets;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Indexing;

public sealed class CredentialFingerprintKeyConfiguration : IEntityTypeConfiguration<CredentialFingerprintKey>
{
    public void Configure(EntityTypeBuilder<CredentialFingerprintKey> b)
    {
        b.ToTable("credential_fingerprint_keys", "indexing");
        b.HasKey(x => x.TenantId);
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<SecretEnvelope>().WithMany().HasForeignKey(x => new { x.TenantId, x.SecretId })
            .HasPrincipalKey(x => new { x.TenantId, x.SecretId })
            .OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
}
