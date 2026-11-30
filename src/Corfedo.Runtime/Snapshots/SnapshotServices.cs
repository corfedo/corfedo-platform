using Corfedo.Runtime.Changes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Corfedo.Runtime.Snapshots;

/// <summary>The registration of snapshot stores, which components add through <see cref="Composition.SnapshotStores"/>.</summary>
internal static class SnapshotServices
{
    /// <summary>
    /// Registers a store for <typeparamref name="TSource"/> as a change-feed subscriber, with options from <paramref name="options"/>
    /// resolved when the store is created.
    /// </summary>
    internal static IServiceCollection Register<TKey, TValue, TSource>(IServiceCollection services, Func<IServiceProvider, SnapshotStoreOptions> options)
        where TKey : notnull where TValue : class where TSource : class, ISnapshotSource<TKey, TValue>
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<TSource>();
        services.TryAddSingleton(provider => new SnapshotStore<TKey, TValue>(TSource.Name, TSource.Kinds, provider.GetRequiredService<TSource>(), options(provider),
            provider.GetRequiredService<ChangeFeedClock>(), provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<SnapshotStore<TKey, TValue>>>()));
        // Components sharing a store each add it; the listener applies it once.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IChangeFeedSubscriber, SnapshotStore<TKey, TValue>>(
            provider => provider.GetRequiredService<SnapshotStore<TKey, TValue>>()));
        return services;
    }
}
