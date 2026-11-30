using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Fleet;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Corfedo.Work;

namespace Corfedo.Data.Configuration.Indexing;

public sealed class IndexBuildAttemptConfiguration : IEntityTypeConfiguration<IndexBuildAttempt>
{
    public void Configure(EntityTypeBuilder<IndexBuildAttempt> b)
    {
        b.ToTable("build_attempts", "indexing", t =>
        {
            t.HasCheckConstraint("attempt_state", "\"AttemptNumber\" > 0 AND \"State\" BETWEEN 0 AND 7");
            t.HasCheckConstraint("attempt_assignment", """
                ("AssignedAt" IS NOT NULL AND "AssignedAt" >= "CreatedAt" AND "State" <> 7)
                OR ("AssignedAt" IS NULL AND "State" IN (3,4,7)
                  AND "CompletionReceivedAt" IS NULL
                  AND ("State" = 7 OR ("StorageChargeBytes" = 0 AND "StorageState" = 2)))
                """);
            t.HasCheckConstraint("attempt_progress", "\"ProgressSequence\" >= 0 AND \"Phase\" BETWEEN 0 AND 5 AND \"FilesProcessed\" >= 0 AND \"BytesProcessed\" >= 0 AND \"SymbolsExtracted\" >= 0 AND \"BytesUploaded\" >= 0");
            t.HasCheckConstraint("attempt_completion", """
                COALESCE((
                  ("CompletionId" IS NULL AND "CompletionFingerprint" IS NULL AND "CompletionReceivedAt" IS NULL
                    AND "CompletionPayload" IS NULL AND "CompletionPayloadVersion" IS NULL AND "CompletionOutcomeKind" IS NULL
                    AND "FailureKind" IS NULL AND "State" IN (0,3,4,7)
                    AND (("State" IN (0,7) AND "CompletedAt" IS NULL) OR ("State" IN (3,4) AND "CompletedAt" IS NOT NULL)))
                  OR ("CompletionId" IS NOT NULL AND octet_length("CompletionFingerprint") = 32 AND "CompletionReceivedAt" IS NOT NULL
                    AND "CompletionOutcomeKind" IN (3,4) AND "CompletionPayloadVersion" = 1 AND octet_length("CompletionPayload") BETWEEN 1 AND 4194304
                    AND (("State" = 5 AND "CompletedAt" IS NULL AND "FailureKind" IS NULL)
                      OR ("CompletedAt" IS NOT NULL AND (("State" = 1 AND "CompletionOutcomeKind" = 3 AND "FailureKind" IS NULL)
                        OR ("State" = 2 AND "CompletionOutcomeKind" = 4 AND "FailureKind" BETWEEN 1 AND 6)
                        OR ("State" IN (4,6) AND "FailureKind" IS NULL)))))
                ), FALSE)
                """);
            t.HasCheckConstraint("attempt_validation", """
                "ValidationFailureCount" >= 0 AND "ValidationMissingObservationCount" >= 0
                AND (("ValidationMissingSince" IS NULL AND "ValidationMissingArtifactHash" IS NULL AND "ValidationMissingObservationCount" = 0)
                  OR ("ValidationMissingSince" IS NOT NULL AND "ValidationMissingArtifactHash" IS NOT NULL
                    AND octet_length("ValidationMissingArtifactHash") = 32 AND "ValidationMissingObservationCount" > 0))
                """);
            // Held attempts reserve at least the build cap. A reclaimed prefix holds nothing; only terminal attempts are reclaimed.
            t.HasCheckConstraint("attempt_capacity", """
                "MaximumOutputBytes" > 0 AND "StorageChargeBytes" >= 0 AND "StorageState" BETWEEN 0 AND 2
                AND (("State" IN (0,5,7) AND "CompletionCapacityHeld" AND "StorageChargeBytes" >= "MaximumOutputBytes" AND "StorageState" = 0)
                  OR ("State" NOT IN (0,5,7) AND NOT "CompletionCapacityHeld"))
                AND ("StorageState" = 0 OR "State" NOT IN (0,5,7))
                AND ("StorageState" <> 2 OR "StorageChargeBytes" = 0)
                """);
        });

        b.HasKey(x => new { x.BuildId, x.AttemptNumber });
        b.HasAlternateKey(x => new { x.TenantId, x.RepositoryId, x.BuildId, x.AttemptNumber });

        b.HasOne<IndexBuild>().WithMany().HasForeignKey(x => new { x.TenantId, x.RepositoryId, x.BuildId })
            .HasPrincipalKey(x => new { x.TenantId, x.RepositoryId, x.BuildId }).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<EngineIncarnation>().WithMany().HasForeignKey(x => new { x.WorkerId, x.WorkerIncarnation })
            .OnDelete(DeleteBehavior.Restrict);

        b.HasIndex(x => new { x.TenantId, x.CompletionCapacityHeld }).HasFilter("\"CompletionCapacityHeld\"");
        b.HasIndex(x => x.OutputKeyPrefix);
        b.HasIndex(x => new { x.StorageState, x.State }).HasFilter("\"StorageState\" <> 2");
        // Preferred cache: a repository's latest accepted attempt.
        b.HasIndex(x => new { x.TenantId, x.RepositoryId, x.CompletedAt }).HasFilter("\"State\" = 1");

        b.Property(x => x.AssignedAt).IsConcurrencyToken();
        b.Property(x => x.ValidationLastErrorCode).HasMaxLength(96);

        b.HasIndex(x => new { x.WorkerId, x.WorkerIncarnation, x.State });

        b.Property(x => x.WorkerId).HasMaxLength(128);
        b.Property(x => x.OutputBackend).HasMaxLength(128);
        b.Property(x => x.OutputKeyPrefix).HasMaxLength(512);
        b.Property(x => x.State).IsConcurrencyToken();
        foreach (var name in new[]
        {
            nameof(IndexBuildAttempt.WorkerId),
            nameof(IndexBuildAttempt.WorkerIncarnation),
            nameof(IndexBuildAttempt.CacheId),
            nameof(IndexBuildAttempt.CreatedAt),
            nameof(IndexBuildAttempt.MaximumOutputBytes),
            nameof(IndexBuildAttempt.OutputBackend),
            nameof(IndexBuildAttempt.OutputKeyPrefix)
        })
            b.Property(name).HasAnnotation(PersistencePolicy.Immutable, true);
        foreach (var name in new[]
        {
            nameof(IndexBuildAttempt.ProgressSequence),
            nameof(IndexBuildAttempt.FilesProcessed),
            nameof(IndexBuildAttempt.BytesProcessed),
            nameof(IndexBuildAttempt.SymbolsExtracted),
            nameof(IndexBuildAttempt.BytesUploaded)
        })
            b.Property<decimal>(name).HasPrecision(20, 0);
        // Completion validation's lease; Corfedo Work owns its fields (CompletionValidationLeases). The indexer's lease is on the build.
        b.HasLease(CompletionValidationLeases.Source);

        b.Classify(PersistenceClassification.TenantOwned);
    }
}
