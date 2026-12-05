using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Indexing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Corfedo.Work;

namespace Corfedo.Data.Configuration.Indexing;

public sealed class IndexBuildConfiguration : IEntityTypeConfiguration<IndexBuild>
{
    public void Configure(EntityTypeBuilder<IndexBuild> b)
    {
        b.ToTable("builds", "indexing", t =>
        {
            t.HasCheckConstraint("index_build_state", "\"Generation\" > 0 AND \"ConfigurationRevision\" > 0 AND \"CurrentAttemptNumber\" >= 0 AND \"AttemptsUsed\" BETWEEN 0 AND \"CurrentAttemptNumber\" AND \"State\" BETWEEN 0 AND 5");
            t.HasCheckConstraint("index_build_inputs", "octet_length(\"SettingsHash\") = 32 AND octet_length(\"WorkspaceInputsHash\") = 32 AND octet_length(\"PolicyHash\") = 32 "
                + "AND \"PolicyRevision\" > 0 AND \"ArtifactFormat\" > 0 AND \"OutputRevision\" >= 0 AND \"PinnedCommit\" ~ '^([0-9a-f]{40}|[0-9a-f]{64})$' AND (\"AcceptedManifestHash\" IS NULL OR octet_length(\"AcceptedManifestHash\") = 32) "
                + "AND (\"AcceptedManifestHash\" IS NULL) = (\"CommittedAt\" IS NULL)");
            t.HasCheckConstraint("index_build_origin", "\"Origin\" BETWEEN 0 AND 3 AND (\"Origin\" = 0) = (\"RequestedBy\" IS NOT NULL) "
                + "AND (\"Origin\" = 1) = (\"DiscoveryRuleId\" IS NOT NULL) AND (\"Origin\" = 2) = (\"ForgeConnectionId\" IS NOT NULL)");
        });

        b.HasKey(x => x.BuildId);
        b.HasAlternateKey(x => new { x.TenantId, x.RepositoryId, x.BuildId });
        b.HasIndex(x => new { x.RepositoryId, x.Generation }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.RepositoryId, x.RequestIdempotencyKey }).IsUnique();
        b.HasIndex(x => new { x.State, x.RequestedAt, x.BuildId });
        // The newest rebuild after input changes, where the rebuild reconciler's next round starts.
        b.HasIndex(x => x.RequestedAt).HasFilter("\"Origin\" = 3");

        b.Property(x => x.State).IsConcurrencyToken();
        b.Property(x => x.CurrentAttemptNumber).IsConcurrencyToken();
        foreach (var hash in new[] { nameof(IndexBuild.SettingsHash), nameof(IndexBuild.WorkspaceInputsHash), nameof(IndexBuild.PolicyHash) })
            b.Property<byte[]>(hash).Metadata.SetValueComparer(new ValueComparer<byte[]>(
                (left, right) => left!.SequenceEqual(right!),
                value => System.Collections.StructuralComparisons.StructuralEqualityComparer.GetHashCode(value),
                value => value.ToArray()));
        b.Property(x => x.RefSelector).HasMaxLength(1024);
        b.Property(x => x.PinnedCommit).HasMaxLength(64);
        // Bounded like the repository's CurrentName it copies.
        b.Property(x => x.RepositoryName).HasMaxLength(512);
        foreach (var name in new[]
        {
            nameof(IndexBuild.Generation),
            nameof(IndexBuild.RequestIdempotencyKey),
            nameof(IndexBuild.RequestedBy),
            nameof(IndexBuild.Origin),
            nameof(IndexBuild.DiscoveryRuleId),
            nameof(IndexBuild.ForgeConnectionId),
            nameof(IndexBuild.ConfigurationRevision),
            nameof(IndexBuild.RefSelector),
            nameof(IndexBuild.SettingsHash),
            nameof(IndexBuild.WorkspaceInputsHash),
            nameof(IndexBuild.PolicyHash),
            nameof(IndexBuild.PolicyRevision),
            nameof(IndexBuild.ArtifactFormat),
            nameof(IndexBuild.OutputRevision),
            nameof(IndexBuild.RepositoryName),
            nameof(IndexBuild.PinnedCommit),
            nameof(IndexBuild.RequestedAt)
        })
            b.Property(name).HasAnnotation(PersistencePolicy.Immutable, true);
        b.ComplexProperty(x => x.CapturedSettings, s =>
        {
            s.ToJson();
            s.HasPropertyAnnotation(PersistencePolicy.Immutable, true);
        });

        b.HasOne<Repository>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId })
            .HasPrincipalKey(x => new { x.TenantId, x.RepositoryId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<TenantMembership>().WithMany().HasForeignKey(x => new { x.TenantId, x.RequestedBy }).OnDelete(DeleteBehavior.Restrict);

        // The indexer's lease; Corfedo Work owns its fields, with CurrentAttemptNumber as the epoch (BuildLeases).
        b.HasLease(BuildLeases.Source);

        b.Classify(PersistenceClassification.TenantOwned);
    }
}
