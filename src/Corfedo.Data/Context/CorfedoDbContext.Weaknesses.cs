using Corfedo.Data.Entities.Weaknesses;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Data.Context;

public partial class CorfedoDbContext
{
    public DbSet<WeaknessCatalogue> WeaknessCatalogues => Set<WeaknessCatalogue>();
    public DbSet<WeaknessEntry> WeaknessEntries => Set<WeaknessEntry>();
}
