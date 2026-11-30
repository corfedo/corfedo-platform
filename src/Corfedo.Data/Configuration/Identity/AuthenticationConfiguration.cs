using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Secrets;
using Corfedo.Data.Entities.System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Identity;

public sealed class AuthenticationConfiguration : IEntityTypeConfiguration<ExternalIdentity>, IEntityTypeConfiguration<SignInConnection>,
    IEntityTypeConfiguration<SignInConnectionRevision>, IEntityTypeConfiguration<TenantSignInConnection>, IEntityTypeConfiguration<SignInSecret>,
    IEntityTypeConfiguration<AuthenticationSession>, IEntityTypeConfiguration<TenantActorGrant>,
    IEntityTypeConfiguration<TenantGroupGrant>, IEntityTypeConfiguration<Installation>,
    IEntityTypeConfiguration<DataProtectionKey>, IEntityTypeConfiguration<SecretEnvelope>, IEntityTypeConfiguration<InstallationSecret>,
    IEntityTypeConfiguration<VerificationSecret>
{
    public void Configure(EntityTypeBuilder<ExternalIdentity> b)
    {
        b.ToTable("external_identities", "identity", t => t.HasCheckConstraint("external_identity_bounded", "octet_length(\"Issuer\") BETWEEN 1 AND 512 AND octet_length(\"Subject\") BETWEEN 1 AND 512"));
        b.HasKey(x => new { x.Issuer, x.SubjectMapping, x.Subject }); b.Property(x => x.Issuer).HasMaxLength(512); b.Property(x => x.Subject).HasMaxLength(512);
        b.Property(x => x.ActorId).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.DisplayName).HasMaxLength(200); b.Property(x => x.Email).HasMaxLength(320);
        b.HasOne<Actor>().WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.InstallationIdentity);
    }
    public void Configure(EntityTypeBuilder<SignInConnection> b)
    {
        b.ToTable("sign_in_connections", "identity", t =>
        {
            t.HasCheckConstraint("sign_in_connection_revisions", "\"Revision\" > 0 AND \"IdentityRevision\" > 0 AND \"LastConfigurationRevision\" > 0");
            // Drafts and tested drafts have only a candidate; enabled and disabled connections have a working revision; removed ones have neither.
            t.HasCheckConstraint("sign_in_connection_state", "\"State\" IN (0, 1, 2, 3, 4)"
                + " AND (\"State\" = 4 OR (\"State\" IN (0, 1)) = (\"WorkingRevision\" IS NULL))"
                + " AND (\"State\" NOT IN (0, 1) OR \"CandidateRevision\" IS NOT NULL)"
                + " AND (\"State\" <> 4 OR \"WorkingRevision\" IS NULL AND \"CandidateRevision\" IS NULL)");
        });
        b.HasKey(x => x.ConnectionId); b.HasAlternateKey(x => new { x.TenantId, x.ConnectionId });
        b.Property(x => x.Name).HasMaxLength(100); b.Property(x => x.ManagedKey).HasMaxLength(100);
        b.HasIndex(x => x.ManagedKey).IsUnique().HasFilter("\"ManagedKey\" IS NOT NULL");
        b.Property(x => x.ManagedKey).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.CreatedAt).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.TestSubject).HasMaxLength(512); b.Property(x => x.TestEmail).HasMaxLength(320); b.Property(x => x.TestDisplayName).HasMaxLength(200);
        b.Property(x => x.Revision).IsConcurrencyToken();
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<SignInConnectionRevision> b)
    {
        b.ToTable("sign_in_connection_revisions", "identity", t =>
        {
            t.HasCheckConstraint("sign_in_revision_bounded", "\"Revision\" > 0 AND octet_length(\"Issuer\") BETWEEN 1 AND 512 AND octet_length(\"ClientId\") BETWEEN 1 AND 256");
            t.HasCheckConstraint("sign_in_revision_secret", "(\"SecretId\" IS NULL) <> (\"InstallationSecretId\" IS NULL)");
            t.HasCheckConstraint("sign_in_revision_groups", "(\"GroupsClaim\" IS NULL) = (\"GroupsClaimAbsent\" IS NULL)");
        });
        b.HasKey(x => new { x.TenantId, x.ConnectionId, x.Revision });
        b.Property(x => x.Issuer).HasMaxLength(512); b.Property(x => x.ClientId).HasMaxLength(256);
        b.Property(x => x.EmailClaim).HasMaxLength(100); b.Property(x => x.DisplayNameClaim).HasMaxLength(100);
        b.Property(x => x.GroupsClaim).HasMaxLength(100);
        b.ComplexCollection(x => x.AdmissionConditions, c => { c.ToJson(); c.HasPropertyAnnotation(PersistencePolicy.Immutable, true); });
        foreach (var name in new[] { nameof(SignInConnectionRevision.Issuer), nameof(SignInConnectionRevision.ClientId), nameof(SignInConnectionRevision.Scopes),
            nameof(SignInConnectionRevision.Template), nameof(SignInConnectionRevision.SubjectMapping), nameof(SignInConnectionRevision.EmailClaim),
            nameof(SignInConnectionRevision.DisplayNameClaim), nameof(SignInConnectionRevision.GroupsClaim), nameof(SignInConnectionRevision.GroupsClaimAbsent),
            nameof(SignInConnectionRevision.CreatedAt) })
            b.Property(name).HasAnnotation(PersistencePolicy.Immutable, true);
        b.HasOne<SignInConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConnectionId })
            .HasPrincipalKey(x => new { x.TenantId, x.ConnectionId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<SignInSecret>().WithMany().HasForeignKey(x => new { x.TenantId, x.SecretId })
            .HasPrincipalKey(x => new { x.TenantId, x.SecretId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<InstallationSecret>().WithMany().HasForeignKey(x => x.InstallationSecretId).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<TenantSignInConnection> b)
    {
        b.ToTable("tenant_sign_in_connections", "identity"); b.HasKey(x => new { x.TenantId, x.ConnectionId });
        b.HasOne<SignInConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConnectionId })
            .HasPrincipalKey(x => new { x.TenantId, x.ConnectionId }).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.TenantId).IsUnique().HasFilter("\"Preferred\"");
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<SignInSecret> b)
    {
        b.ToTable("sign_in_envelopes", "secrets", t => t.HasCheckConstraint("sign_in_secret_crypto", "octet_length(\"Nonce\") = 12 AND octet_length(\"Tag\") = 16"));
        b.HasKey(x => x.SecretId); b.HasAlternateKey(x => new { x.TenantId, x.SecretId });
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.Purpose).HasMaxLength(128).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.KeyId).HasMaxLength(128); b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<AuthenticationSession> b)
    {
        b.ToTable("sessions", "identity", t =>
        {
            t.HasCheckConstraint("session_times", "\"ExpiresAt\" > \"CreatedAt\" AND \"ActorSecurityRevision\" > 0 AND \"Revision\" > 0 AND \"IdentityRevision\" > 0");
        });
        b.HasKey(x => x.SessionId);
        b.Property(x => x.Revision).IsConcurrencyToken();
        b.Property(x => x.UpstreamAuthenticatedAt).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.UpstreamAcr).HasMaxLength(200).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.UpstreamAmr).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.ActorId).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.ConnectionId).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.IdentityRevision).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.TenantId).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.ActorSecurityRevision).HasAnnotation(PersistencePolicy.Immutable, true);
        b.ComplexCollection(x => x.AdmissionClaims, c => { c.ToJson(); c.HasPropertyAnnotation(PersistencePolicy.Immutable, true); });
        b.Property(x => x.GroupClaimValues).HasAnnotation(PersistencePolicy.Immutable, true);
        b.HasOne<Actor>().WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<SignInConnection>().WithMany().HasForeignKey(x => x.ConnectionId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.ExpiresAt); b.Classify(PersistenceClassification.InstallationIdentity);
    }
    public void Configure(EntityTypeBuilder<TenantActorGrant> b)
    {
        b.ToTable("actor_grants", "identity", t => t.HasCheckConstraint("tenant_actor_role", "\"Role\" IN (0, 1, 2, 3, 6, 7, 8)")); b.HasKey(x => new { x.TenantId, x.ActorId, x.Role });
        b.HasOne<TenantMembership>().WithMany().HasForeignKey(x => new { x.TenantId, x.ActorId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<TenantGroupGrant> b)
    {
        b.ToTable("group_grants", "identity", t => t.HasCheckConstraint("tenant_group_role", "\"Role\" IN (0, 1, 2, 3, 6, 7, 8)")); b.HasKey(x => new { x.TenantId, x.GroupId, x.Role });
        b.HasOne<Group>().WithMany().HasForeignKey(x => new { x.TenantId, x.GroupId })
            .HasPrincipalKey(x => new { x.TenantId, x.GroupId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<Installation> b)
    {
        b.ToTable("installation", "system", t =>
        {
            t.HasCheckConstraint("single_installation", "\"InstallationId\" = 1 AND \"ConfigurationRevision\" > 0");
            // Setup stores the hosting mode with the first workspace, and completes only after it.
            t.HasCheckConstraint("installation_setup", "(\"SingleTenant\" IS NULL) = (\"DefaultTenantId\" IS NULL)"
                + " AND (\"SetupCompletedAt\" IS NULL OR \"DefaultTenantId\" IS NOT NULL)");
        });
        b.HasKey(x => x.InstallationId); b.Property(x => x.InstallationId).ValueGeneratedNever();
        b.Property(x => x.ConfigurationRevision).IsConcurrencyToken();
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.DefaultTenantId).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.InstallationOperational);
    }
    public void Configure(EntityTypeBuilder<DataProtectionKey> b)
    {
        b.ToTable("data_protection_keys", "system"); b.HasKey(x => x.KeyId); b.Property(x => x.FriendlyName).HasMaxLength(200);
        b.Classify(PersistenceClassification.InstallationOperational, appendOnly: true);
    }
    public void Configure(EntityTypeBuilder<SecretEnvelope> b)
    {
        b.ToTable("tenant_envelopes", "secrets", t => t.HasCheckConstraint("tenant_secret_crypto", "octet_length(\"Nonce\") = 12 AND octet_length(\"Tag\") = 16"));
        b.HasKey(x => x.SecretId); b.HasAlternateKey(x => new { x.TenantId, x.SecretId });
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.Purpose).HasMaxLength(128).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.KeyId).HasMaxLength(128); b.Classify(PersistenceClassification.TenantOwned);
    }
    public void Configure(EntityTypeBuilder<InstallationSecret> b)
    {
        b.ToTable("installation_envelopes", "secrets", t => t.HasCheckConstraint("installation_secret_crypto", "octet_length(\"Nonce\") = 12 AND octet_length(\"Tag\") = 16"));
        b.HasKey(x => x.SecretId); b.Property(x => x.Purpose).HasMaxLength(128).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.KeyId).HasMaxLength(128); b.Classify(PersistenceClassification.InstallationOperational);
    }
    public void Configure(EntityTypeBuilder<VerificationSecret> b)
    {
        b.ToTable("verification_envelopes", "secrets", t => t.HasCheckConstraint("verification_secret_crypto", "octet_length(\"Nonce\") = 12 AND octet_length(\"Tag\") = 16"));
        b.HasKey(x => x.SecretId); b.HasAlternateKey(x => new { x.TenantId, x.SecretId });
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.Purpose).HasMaxLength(128).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.KeyId).HasMaxLength(128); b.Classify(PersistenceClassification.TenantOwned);
    }
}
