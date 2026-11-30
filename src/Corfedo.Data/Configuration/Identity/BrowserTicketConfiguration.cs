using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Corfedo.Data.Configuration.Identity;

public sealed class BrowserTicketConfiguration : IEntityTypeConfiguration<BrowserTicket>
{
    public void Configure(EntityTypeBuilder<BrowserTicket> b)
    {
        b.ToTable("browser_tickets", "system", t => t.HasCheckConstraint("ticket_bounds", "length(\"TicketHash\") = 64 AND octet_length(\"ProtectedTicket\") BETWEEN 1 AND 65536"));
        b.HasKey(x => x.TicketHash);
        b.Property(x => x.TicketHash).HasMaxLength(64);
        b.Property(x => x.SessionId).HasAnnotation(PersistencePolicy.Immutable, true);
        b.HasOne<AuthenticationSession>().WithMany().HasForeignKey(x => x.SessionId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.ExpiresAt);
        b.Classify(PersistenceClassification.InstallationOperational);
    }
}
