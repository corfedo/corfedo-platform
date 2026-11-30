using Corfedo.Troupe;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Runtime.Snapshots.Composition;

/// <summary>Snapshot stores added by a component, which declares the store's optional <c>Snapshots:&lt;source name&gt;</c> section.</summary>
public static class SnapshotStores
{
    /// <summary>
    /// Registers a store for <typeparamref name="TSource"/> as a change-feed subscriber, with <see cref="SnapshotStoreOptions"/> bound from
    /// <c>Snapshots:&lt;source name&gt;</c> when the store is created, and requires the change feed that keeps the store current.
    /// </summary>
    public static void Add<TKey, TValue, TSource>(IContributorBuilder component)
        where TKey : notnull where TValue : class where TSource : class, ISnapshotSource<TKey, TValue>
    {
        var section = "Snapshots:" + TSource.Name;
        component.Requires<Changes.Composition.ChangeFeed>().ReadsConfiguration(section, required: false);
        component.Services(services => SnapshotServices.Register<TKey, TValue, TSource>(services,
            provider => provider.GetRequiredService<IConfiguration>().GetSection(section).Get<SnapshotStoreOptions>() ?? new()));
    }
}
