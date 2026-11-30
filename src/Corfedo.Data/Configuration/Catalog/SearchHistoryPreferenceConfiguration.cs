using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Catalog;

public sealed class SearchHistoryPreferenceConfiguration : IEntityTypeConfiguration<SearchHistoryPreference>
{
    public void Configure(EntityTypeBuilder<SearchHistoryPreference> b)
    {
        b.ToTable("search_history_preferences", "catalog");
        b.HasKey(x => x.ActorId);
        b.Property(x => x.ActorId).ValueGeneratedNever();
        b.HasOne<Actor>().WithOne().HasForeignKey<SearchHistoryPreference>(x => x.ActorId).OnDelete(DeleteBehavior.Restrict);
        b.Classify(PersistenceClassification.InstallationOperational);
    }
}
