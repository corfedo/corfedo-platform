using Corfedo.Data.Entities.System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Operations;

public sealed class SchemaReleaseConfiguration : IEntityTypeConfiguration<SchemaRelease>
{
    public void Configure(EntityTypeBuilder<SchemaRelease> b)
    {
        b.ToTable("schema_release", "system", t => t.HasCheckConstraint("schema_release_row", $"""
            "Id" = 1 AND octet_length("Release") BETWEEN 1 AND {SchemaRelease.MaxReleaseBytes} AND cardinality("Starts") <= {SchemaRelease.MaxStarts} AND array_position("Starts", NULL) IS NULL
            AND octet_length(array_to_string("Starts", ',')) <= {SchemaRelease.MaxStartsBytes}
            """));

        b.HasKey(x => x.Id);

        b.Property(x => x.Id).ValueGeneratedNever();

        b.Classify(PersistenceClassification.InstallationOperational);
    }
}
