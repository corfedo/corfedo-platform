using Corfedo.Data.Context;
using Corfedo.Data.Execution;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Search.State;

/// <summary>Short, independently disposed read contexts with an explicit database scope.</summary>
public sealed class ReadContextFactory(DbContextOptions<CorfedoDbContext> options) : IDbContextFactory<CorfedoDbContext>
{
    public CorfedoDbContext CreateDbContext() => new(options, new() { Kind = DatabaseAccessKind.System });
    public CorfedoDbContext ForTenant(Guid tenant, Guid? actor = null) =>
        new(options, new() { Kind = actor is null ? DatabaseAccessKind.System : DatabaseAccessKind.Tenant, TenantId = tenant, ActorId = actor });
}
