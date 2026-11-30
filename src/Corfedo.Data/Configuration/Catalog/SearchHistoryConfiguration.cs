using Corfedo.Data.Entities.Catalog;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Catalog;

public sealed class SearchHistoryConfiguration : IEntityTypeConfiguration<SearchHistoryEntry>
{
    public void Configure(EntityTypeBuilder<SearchHistoryEntry> b)
    {
        b.ToTable("search_history", "catalog", t =>
        {
            t.HasCheckConstraint("search_history_query", "char_length(\"Query\") BETWEEN 1 AND 16384");
            t.HasCheckConstraint("search_history_options", "\"CaseMode\" BETWEEN 0 AND 1 AND \"ResultType\" BETWEEN 1 AND 4");
            t.HasCheckConstraint("search_history_hash", "octet_length(\"CanonicalHash\") = 32");
        });
        b.HasKey(x => x.EntryId);
        b.Property(x => x.ActorId).HasAnnotation(PersistencePolicy.Immutable, true);
        b.Property(x => x.Query).HasMaxLength(16384);
        b.ComplexProperty(x => x.Scope, scope => scope.ToJson());
        b.HasIndex(x => new { x.TenantId, x.ActorId, x.CanonicalHash }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.ActorId, x.LastSubmittedAt, x.EntryId });
        // Retention deletes expired entries across tenants.
        b.HasIndex(x => x.LastSubmittedAt);
        // The recorder caps each actor's history in a workspace at 100 entries. Entries outlive the membership; retention expires them.
        b.Classify(PersistenceClassification.TenantOwned);
    }
}
