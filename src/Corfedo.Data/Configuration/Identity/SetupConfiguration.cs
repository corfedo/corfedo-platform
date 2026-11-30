using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Identity;

public sealed class SetupConfiguration : IEntityTypeConfiguration<SetupSession>, IEntityTypeConfiguration<RecoveryCapability>
{
    public void Configure(EntityTypeBuilder<SetupSession> b)
    {
        b.ToTable("setup_sessions", "system", t =>
        {
            t.HasCheckConstraint("setup_session_bounds", "\"Purpose\" IN (0, 1) AND octet_length(\"TokenHash\") = 32 AND \"ExpiresAt\" > \"CreatedAt\" AND \"Revision\" > 0"
                + " AND (\"HandOffHash\" IS NULL) = (\"HandOffExpiresAt\" IS NULL) AND (\"HandOffHash\" IS NULL OR octet_length(\"HandOffHash\") = 32)");
            t.HasCheckConstraint("setup_session_test", "(\"TestKind\" IS NULL) = (\"TestConnectionId\" IS NULL) AND (\"TestKind\" IS NULL) = (\"TestRevision\" IS NULL)"
                + " AND (\"TestKind\" IS NULL) = (\"TestSubject\" IS NULL) AND (\"TestKind\" IS NULL) = (\"TestAdmitted\" IS NULL)"
                + " AND (\"TestKind\" IS NULL) = (\"TestedAt\" IS NULL) AND (\"TestKind\" IS NULL OR \"TestKind\" IN (0, 1))");
        });
        b.HasKey(x => x.SessionId);
        foreach (var name in new[] { nameof(SetupSession.Purpose), nameof(SetupSession.WorkspaceId), nameof(SetupSession.CreatedAt), nameof(SetupSession.ExpiresAt) })
            b.Property(name).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.TestSubject).HasMaxLength(512); b.Property(x => x.TestEmail).HasMaxLength(320); b.Property(x => x.TestDisplayName).HasMaxLength(200);
        b.Property(x => x.Revision).IsConcurrencyToken();
        b.HasIndex(x => x.ExpiresAt);
        b.Classify(PersistenceClassification.InstallationOperational);
    }

    public void Configure(EntityTypeBuilder<RecoveryCapability> b)
    {
        b.ToTable("recovery_capabilities", "system", t => t.HasCheckConstraint("recovery_capability_bounds",
            "octet_length(\"TokenHash\") = 32 AND \"ExpiresAt\" > \"CreatedAt\""));
        b.HasKey(x => x.CapabilityId);
        foreach (var name in new[] { nameof(RecoveryCapability.TokenHash), nameof(RecoveryCapability.CreatedAt), nameof(RecoveryCapability.ExpiresAt) })
            b.Property(name).HasAnnotation(PersistencePolicy.Immutable, true);
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.ExpiresAt);
        b.Classify(PersistenceClassification.InstallationOperational);
    }
}
