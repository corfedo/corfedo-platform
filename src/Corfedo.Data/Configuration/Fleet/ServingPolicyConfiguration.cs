using Corfedo.Data.Entities.Fleet;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Fleet;

public sealed class ServingPolicyConfiguration : IEntityTypeConfiguration<ServingPolicyState>
{
    public void Configure(EntityTypeBuilder<ServingPolicyState> b)
    {
        b.ToTable("policy", "serving", t => t.HasCheckConstraint("serving_policy_bounds",
            "\"Id\" = 1 AND \"Revision\" > 0 AND \"ReplicaCount\" BETWEEN 1 AND 3 AND \"RetentionSeconds\" BETWEEN 30 AND 3600"));
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Revision).IsConcurrencyToken();
        b.HasData(new ServingPolicyState());
        b.Classify(PersistenceClassification.InstallationOperational);
    }
}
