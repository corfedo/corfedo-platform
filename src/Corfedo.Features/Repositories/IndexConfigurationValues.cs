using Corfedo.Contracts.Repositories;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Repositories;

/// <summary>A repository's index configuration row: its stored settings, their contract shape and the settings hash the row keeps.</summary>
public static class IndexConfigurationValues
{
    // SQL data migrations can change stored settings but cannot compute this hash, so migrate recomputes stale settings hashes.
    public static async Task<int> RehashAsync(CorfedoDbContext db, CancellationToken cancellationToken)
    {
        var changed = 0;
        foreach (var configuration in await db.AcrossTenants(db.RepositoryIndexConfigurations).ToListAsync(cancellationToken))
        {
            var hash = BuildInputs.Settings(Read(configuration.Settings));
            if (hash.AsSpan().SequenceEqual(configuration.SettingsHash)) continue;
            configuration.SettingsHash = hash;
            changed++;
        }
        await db.SaveChangesAsync(cancellationToken);
        return changed;
    }

    public static IndexingSettings Store(RepositoryIndexSettings value) => new()
    {
        ExcludeOverrides = value.ExcludeOverrides.ToArray(), IncludeOverrides = value.IncludeOverrides.ToArray(),
        MaxFileBytes = value.MaxFileBytes, MaxPartitionBytes = value.MaxPartitionBytes,
        IdentifierBudgetPerModule = value.IdentifierBudgetPerModule, ImportBudgetPerModule = value.ImportBudgetPerModule,
        DependenciesEnabled = value.DependenciesEnabled, IncludeDependencyFiles = value.IncludeDependencyFiles
    };
    public static RepositoryIndexSettings Read(IndexingSettings value) => new()
    {
        ExcludeOverrides = Array.AsReadOnly(value.ExcludeOverrides.ToArray()),
        IncludeOverrides = Array.AsReadOnly(value.IncludeOverrides.ToArray()), MaxFileBytes = value.MaxFileBytes, MaxPartitionBytes = value.MaxPartitionBytes,
        IdentifierBudgetPerModule = value.IdentifierBudgetPerModule, ImportBudgetPerModule = value.ImportBudgetPerModule,
        DependenciesEnabled = value.DependenciesEnabled, IncludeDependencyFiles = value.IncludeDependencyFiles
    };
    /// <summary>The snake-case names of the settings that differ between two canonical settings.</summary>
    public static IReadOnlyList<string> ChangedSettings(RepositoryIndexSettings from, RepositoryIndexSettings to)
    {
        var names = new List<string>();
        if (!from.ExcludeOverrides.SequenceEqual(to.ExcludeOverrides)) names.Add("exclude_overrides");
        if (!from.IncludeOverrides.SequenceEqual(to.IncludeOverrides)) names.Add("include_overrides");
        if (from.MaxFileBytes != to.MaxFileBytes) names.Add("max_file_bytes");
        if (from.MaxPartitionBytes != to.MaxPartitionBytes) names.Add("max_partition_bytes");
        if (from.IdentifierBudgetPerModule != to.IdentifierBudgetPerModule) names.Add("identifier_budget_per_module");
        if (from.ImportBudgetPerModule != to.ImportBudgetPerModule) names.Add("import_budget_per_module");
        if (from.DependenciesEnabled != to.DependenciesEnabled) names.Add("dependencies_enabled");
        if (from.IncludeDependencyFiles != to.IncludeDependencyFiles) names.Add("include_dependency_files");
        return names.AsReadOnly();
    }

    public static IndexConfigurationSnapshot Snapshot(RepositoryIndexConfiguration value) => new()
    {
        RepositoryId = value.RepositoryId, Revision = value.Revision, RefSelector = value.RefSelector,
        Settings = Read(value.Settings), SettingsHash = Convert.ToHexStringLower(value.SettingsHash)
    };
}
