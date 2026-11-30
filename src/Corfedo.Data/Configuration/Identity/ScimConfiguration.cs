using Corfedo.Data.Entities.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Identity;

public sealed class ScimConfiguration : IEntityTypeConfiguration<ScimDirectory>, IEntityTypeConfiguration<ScimDirectoryUser>,
    IEntityTypeConfiguration<ScimDirectoryCredential>, IEntityTypeConfiguration<ScimGroupHandover>, IEntityTypeConfiguration<ScimRequestProblem>
{
    private const string Live = "\"State\" <> 3";
    private const string LiveUser = "\"DeletedAt\" IS NULL";

    public void Configure(EntityTypeBuilder<ScimDirectory> b)
    {
        b.ToTable("scim_directories", "identity", t =>
        {
            t.HasCheckConstraint("scim_directory_state", "\"State\" IN (0, 1, 2, 3) AND (\"State\" = 3) = (\"DetachedAt\" IS NOT NULL) AND \"Revision\" > 0");
            t.HasCheckConstraint("scim_directory_proof", "(\"ProvenAt\" IS NULL) = (\"ProvenIdentityRevision\" IS NULL)"
                + " AND (\"ProvenAt\" IS NULL) = (\"ProvenByActorId\" IS NULL) AND (\"ProvenAt\" IS NULL) = (\"ProvenUserId\" IS NULL)"
                + " AND (\"State\" IN (0, 3) OR \"ProvenAt\" IS NOT NULL)"
                + " AND (\"ProofAttemptAt\" IS NULL) = (\"ProofAttemptByActorId\" IS NULL) AND (\"ProofAttemptAt\" IS NULL) = (\"ProofAttemptSubject\" IS NULL)"
                + " AND (\"ProofAttemptAt\" IS NULL) = (\"ProofAttemptMatched\" IS NULL)");
            t.HasCheckConstraint("scim_directory_issuer_bounded", "octet_length(\"Issuer\") BETWEEN 1 AND 512");
        });
        b.HasKey(x => x.DirectoryId);
        b.HasAlternateKey(x => new { x.TenantId, x.DirectoryId });
        b.Property(x => x.Issuer).HasMaxLength(512);
        b.Property(x => x.ProofAttemptSubject).HasMaxLength(512);
        b.Property(x => x.Revision).IsConcurrencyToken();
        foreach (var name in new[] { nameof(ScimDirectory.ConnectionId), nameof(ScimDirectory.Preset), nameof(ScimDirectory.Issuer),
            nameof(ScimDirectory.SubjectMapping), nameof(ScimDirectory.CreatedAt), nameof(ScimDirectory.CreatedByActorId) })
            b.Property(name).HasAnnotation(PersistencePolicy.Immutable, true);
        // One live directory per connection and per population.
        b.HasIndex(x => x.ConnectionId).IsUnique().HasFilter(Live);
        b.HasIndex(x => new { x.TenantId, x.Issuer, x.SubjectMapping }).IsUnique().HasFilter(Live);
        b.HasOne<SignInConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConnectionId })
            .HasPrincipalKey(x => new { x.TenantId, x.ConnectionId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<ScimDirectoryUser> b)
    {
        b.ToTable("scim_directory_users", "identity", t =>
        {
            t.HasCheckConstraint("scim_directory_user_bounded", "octet_length(\"UserName\") BETWEEN 1 AND 512 AND octet_length(\"ExternalId\") BETWEEN 1 AND 512"
                + " AND octet_length(\"Subject\") BETWEEN 1 AND 512 AND jsonb_array_length(\"Emails\") <= 20 AND \"Revision\" > 0");
        });
        b.HasKey(x => x.UserId);
        b.Property(x => x.UserName).HasMaxLength(512);
        b.Property(x => x.UserNameKey).HasMaxLength(512);
        b.Property(x => x.ExternalId).HasMaxLength(512);
        b.Property(x => x.Subject).HasMaxLength(512);
        b.Property(x => x.DisplayName).HasMaxLength(200);
        b.Property(x => x.GivenName).HasMaxLength(200);
        b.Property(x => x.FamilyName).HasMaxLength(200);
        b.Property(x => x.FormattedName).HasMaxLength(200);
        b.Property(x => x.Revision).IsConcurrencyToken();
        b.ComplexCollection(x => x.Emails, c => c.ToJson());
        foreach (var name in new[] { nameof(ScimDirectoryUser.DirectoryId), nameof(ScimDirectoryUser.Subject), nameof(ScimDirectoryUser.CreatedAt) })
            b.Property(name).HasAnnotation(PersistencePolicy.Immutable, true);
        b.HasIndex(x => new { x.DirectoryId, x.UserNameKey }).IsUnique().HasFilter(LiveUser);
        b.HasIndex(x => new { x.DirectoryId, x.ExternalId }).IsUnique().HasFilter(LiveUser + " AND \"ExternalId\" IS NOT NULL");
        b.HasIndex(x => new { x.DirectoryId, x.Subject }).IsUnique().HasFilter(LiveUser);
        // One live directory user per membership, across the workspace's directories.
        b.HasIndex(x => new { x.TenantId, x.ActorId }).IsUnique().HasFilter(LiveUser + " AND \"ActorId\" IS NOT NULL");
        b.HasIndex(x => new { x.DirectoryId, x.ActorId });
        b.HasOne<ScimDirectory>().WithMany().HasForeignKey(x => new { x.TenantId, x.DirectoryId })
            .HasPrincipalKey(x => new { x.TenantId, x.DirectoryId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Actor>().WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<ScimDirectoryCredential> b)
    {
        b.ToTable("scim_directory_credentials", "identity", t => t.HasCheckConstraint("scim_directory_credential_hash", "octet_length(\"Hash\") = 32"));
        b.HasKey(x => x.CredentialId);
        b.HasIndex(x => x.Hash).IsUnique();
        b.HasIndex(x => x.DirectoryId);
        foreach (var name in new[] { nameof(ScimDirectoryCredential.DirectoryId), nameof(ScimDirectoryCredential.Hash),
            nameof(ScimDirectoryCredential.CreatedAt), nameof(ScimDirectoryCredential.CreatedByActorId) })
            b.Property(name).HasAnnotation(PersistencePolicy.Immutable, true);
        b.HasOne<ScimDirectory>().WithMany().HasForeignKey(x => new { x.TenantId, x.DirectoryId })
            .HasPrincipalKey(x => new { x.TenantId, x.DirectoryId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<ScimGroupHandover> b)
    {
        b.ToTable("scim_group_handovers", "identity", t =>
        {
            t.HasCheckConstraint("scim_group_handover_match", "\"Match\" IN (0, 1) AND (\"Match\" = 0) = (\"ExternalId\" IS NOT NULL)");
            t.HasCheckConstraint("scim_group_handover_external_id_bounded", "octet_length(\"ExternalId\") BETWEEN 1 AND 512");
        });
        b.HasKey(x => new { x.TenantId, x.GroupId });
        b.Property(x => x.ExternalId).HasMaxLength(512);
        b.HasIndex(x => x.DirectoryId);
        b.HasOne<ScimDirectory>().WithMany().HasForeignKey(x => new { x.TenantId, x.DirectoryId })
            .HasPrincipalKey(x => new { x.TenantId, x.DirectoryId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Group>().WithMany().HasForeignKey(x => new { x.TenantId, x.GroupId })
            .HasPrincipalKey(x => new { x.TenantId, x.GroupId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }

    public void Configure(EntityTypeBuilder<ScimRequestProblem> b)
    {
        b.ToTable("scim_request_problems", "identity", t => t.HasCheckConstraint("scim_request_problem_bounded",
            "octet_length(\"Method\") BETWEEN 1 AND 10 AND octet_length(\"Path\") BETWEEN 1 AND 512 AND octet_length(\"Detail\") <= 1024"
            + " AND octet_length(\"ScimType\") <= 64 AND \"Status\" BETWEEN 400 AND 599 AND octet_length(\"SubjectKey\") <= 512"
            + " AND octet_length(\"SubjectName\") <= 512 AND \"Count\" >= 1"));
        b.HasKey(x => x.ProblemId);
        b.Property(x => x.Method).HasMaxLength(10);
        b.Property(x => x.Path).HasMaxLength(512);
        b.Property(x => x.ScimType).HasMaxLength(64);
        b.Property(x => x.Detail).HasMaxLength(1024);
        b.Property(x => x.SubjectKey).HasMaxLength(512);
        b.Property(x => x.SubjectName).HasMaxLength(512);
        b.HasIndex(x => new { x.DirectoryId, x.Cause, x.ResourceKind, x.SubjectKey }).IsUnique();
        b.HasIndex(x => new { x.DirectoryId, x.LastAt });
        b.HasOne<ScimDirectory>().WithMany().HasForeignKey(x => new { x.TenantId, x.DirectoryId })
            .HasPrincipalKey(x => new { x.TenantId, x.DirectoryId }).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.TenantOwned);
    }
}
