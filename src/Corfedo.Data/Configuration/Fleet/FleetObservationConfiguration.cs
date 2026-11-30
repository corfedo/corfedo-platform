using Corfedo.Data.Entities.Fleet;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Fleet;

public sealed class FleetObservationConfiguration : IEntityTypeConfiguration<FleetObservation>
{
    public void Configure(EntityTypeBuilder<FleetObservation> b)
    {
        b.ToTable("observation", "serving", t => t.HasCheckConstraint("serving_observation_order",
            "\"Id\" = 1 AND \"GapStartedAt\" <= \"ObservingSince\" AND \"ObservingSince\" <= \"ObservedUntil\""));
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Classify(PersistenceClassification.InstallationOperational);
    }
}
