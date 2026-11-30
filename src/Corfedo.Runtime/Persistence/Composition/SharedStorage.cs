using Corfedo.Runtime.Configuration;
using Corfedo.Runtime.Persistence.Storage;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Runtime.Persistence.Composition;

/// <summary>
/// The installation's shared storage (<c>Storage</c>, <see cref="StorageOptions"/>) bound to its storage identity in the database
/// (<see cref="SharedStorageBinding"/>), for the roles that use it. A process starts before <c>artifact-storage configure</c> has
/// activated the identity, and its storage calls fail until then. Once it is active, a process on S3 verifies the bucket's identity
/// marker and versioning status at startup; the disk driver verifies its root on every operation.
/// </summary>
public sealed class SharedStorage : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<ProductDatabase>();
        component.Settings<StorageOptions>(required: true);
        component.Services(services => services.AddSingleton<SharedStorageBinding>()
            .AddSingleton<IStorageDriver>(provider => provider.GetRequiredService<SharedStorageBinding>()));
        component.Check((services, cancellationToken) => services.GetRequiredService<SharedStorageBinding>().StartAsync(cancellationToken));
    }
}
