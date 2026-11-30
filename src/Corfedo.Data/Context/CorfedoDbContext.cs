using Corfedo.Data.Configuration;
using Corfedo.Data.Execution;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Data.Context;

public partial class CorfedoDbContext : DbContext
{
    private readonly DatabaseAccessKind _accessKind;
    private readonly Guid? _tenantId;
    private readonly Guid? _actorId;
    private readonly HashSet<object> _loaded = new(ReferenceEqualityComparer.Instance);

    /// <summary>The tenant the context's tenant-isolated queries are filtered to; null for a context bound to no tenant.</summary>
    public Guid? BoundTenantId => _tenantId;

    public CorfedoDbContext(DbContextOptions<CorfedoDbContext> options, DatabaseAccessScope scope) : base(options)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (!Enum.IsDefined(scope.Kind) || scope.Kind == DatabaseAccessKind.Unspecified
            || scope.TenantId == Guid.Empty || scope.ActorId == Guid.Empty
            || (scope.Kind == DatabaseAccessKind.Tenant && (scope.TenantId is null || scope.ActorId is null))
            || (scope.Kind == DatabaseAccessKind.Identity && scope.TenantId is not null)
            || (scope.Kind == DatabaseAccessKind.Migration && (scope.TenantId is not null || scope.ActorId is not null)))
            throw new InvalidOperationException("A valid, explicit database access scope is required.");
        _accessKind = scope.Kind; _tenantId = scope.TenantId; _actorId = scope.ActorId;
        ChangeTracker.Tracked += (_, args) => { if (args.FromQuery) _loaded.Add(args.Entry.Entity); };
        ChangeTracker.StateChanged += (_, args) => { if (args.NewState == EntityState.Detached) _loaded.Remove(args.Entry.Entity); };
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        configurationBuilder.Conventions.Replace<ForeignKeyIndexConvention>(services =>
            new Configuration.Intelligence.DependencyEvidenceIndexConvention(services.GetRequiredService<ProviderConventionSetBuilderDependencies>()));

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.HasPostgresExtension("pg_trgm");
        modelBuilder.HasPostgresExtension("btree_gist");
        ApplyOAuthFrameworkModel(modelBuilder);
        modelBuilder.Ignore<Entities.Catalog.IndexingSettings>();
        modelBuilder.Ignore<Entities.Catalog.CapturedIndexingSettings>();
        modelBuilder.Ignore<Entities.Catalog.SearchHistoryScope>();
        modelBuilder.Ignore<Entities.Ai.AgentEventPayload>();
        modelBuilder.Ignore<Entities.Ai.AiProviderSettings>();
        modelBuilder.Ignore<Entities.Ai.AgentProfileSettings>();
        modelBuilder.Ignore<Entities.Ai.AgentRunAuthority>();
        modelBuilder.Ignore<Entities.Ai.MessageSourceRestriction>();
        modelBuilder.Ignore<Entities.Ai.MessageContextReference>();
        modelBuilder.Ignore<Entities.Ai.ComposedSection>();
        modelBuilder.Ignore<Entities.Ai.OmittedSection>();
        modelBuilder.Ignore<Entities.Identity.SignInAdmissionCondition>();
        modelBuilder.Ignore<Entities.Identity.ScimEmail>();
        modelBuilder.Ignore<Entities.Integrations.IntegrationResourceSelection>();
        modelBuilder.Ignore<Entities.Integrations.InstallationChannel>();
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(CorfedoDbContext).Assembly);
        ApplyFilters(modelBuilder);
        ApplyCatalogFilters(modelBuilder);
        ApplyIndexingFilters(modelBuilder);
        ApplyServingFilters(modelBuilder);
        ApplyIntelligenceFilters(modelBuilder);
        ApplyOAuthFilters(modelBuilder);
        ApplyAiFilters(modelBuilder);
        ApplyChannelFilters(modelBuilder);
        foreach (var entity in modelBuilder.Model.GetEntityTypes()) _ = entity.ClassificationOf();
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        ValidateTrackedWrites();
        StampChangeSet();
        var inserted = ChangeTracker.Entries().Where(e => e.State == EntityState.Added).Select(e => e.Entity).ToArray();
        var result = base.SaveChanges(acceptAllChangesOnSuccess);
        foreach (var entity in inserted) _loaded.Add(entity);
        return result;
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        ValidateTrackedWrites();
        StampChangeSet();
        var inserted = ChangeTracker.Entries().Where(e => e.State == EntityState.Added).Select(e => e.Entity).ToArray();
        var result = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        foreach (var entity in inserted) _loaded.Add(entity);
        return result;
    }

    // Audit rows of one committed transaction share its ID; a save outside an explicit transaction is its own change set.
    private void StampChangeSet()
    {
        Guid? changeSet = null;
        foreach (var entry in ChangeTracker.Entries<Entities.Audit.AuditEvent>().Where(x => x.State == EntityState.Added))
            entry.Entity.ChangeSetId = changeSet ??= Database.CurrentTransaction?.TransactionId ?? Guid.CreateVersion7();
    }
}
