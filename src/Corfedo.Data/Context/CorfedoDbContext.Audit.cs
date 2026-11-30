using Microsoft.EntityFrameworkCore;
using Corfedo.Data.Entities.Audit;

namespace Corfedo.Data.Context;

public partial class CorfedoDbContext
{
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<AuditEventReference> AuditEventReferences => Set<AuditEventReference>();
}
