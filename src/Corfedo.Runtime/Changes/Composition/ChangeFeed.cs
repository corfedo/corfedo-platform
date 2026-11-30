using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Troupe;
using Corfedo.Work;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Corfedo.Runtime.Changes.Composition;

/// <summary>
/// Follows the change feed on this process's own connection; replicas never coordinate or consume rows. Corfedo Work's signals wake the listener
/// when rows commit (<see cref="ChangeFeedSignals"/>). The listener's clock reports the feed's freshness to readiness; the listener applies each
/// registered subscriber the rows of its declared kinds.
/// </summary>
public sealed class ChangeFeed : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<ProductDatabase>().Requires<DurableWorkSignals>().Requires<ChangeFeedSettings>();
        component.MultipleAllowed<IReadinessContribution>();
        component.Services(services =>
        {
            services.TryAddSingleton(TimeProvider.System);
            services.AddSingleton<ChangeFeedClock>().AddSingleton<IReadinessContribution>(provider => provider.GetRequiredService<ChangeFeedClock>());
            services.AddSingleton(new DatabaseShare(ChangeFeedListener.ApplicationName, 1));
            services.AddSingleton(provider => new ChangeFeedListener(provider.GetRequiredService<DatabaseConnections>().Corfedo,
                provider.GetRequiredService<ChangeFeedOptions>(), provider.GetRequiredService<ChangeFeedClock>(), provider.GetRequiredService<IWorkSignals>(),
                provider.GetServices<IChangeFeedSubscriber>(), provider.GetRequiredService<TimeProvider>(),
                provider.GetRequiredService<ILogger<ChangeFeedListener>>()));
            services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<ChangeFeedListener>());
        });
    }
}
