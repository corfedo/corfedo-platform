using Corfedo.Runtime.Configuration;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Runtime.Security.Composition;

/// <summary>Product secret encryption from the key directory (<c>Secrets:KeyDirectory</c>) and secret storage in the product database.</summary>
public sealed class ProductSecrets : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<ProductDatabase>();
        component.Settings<SecretKeyOptions>(required: true);
        component.Services(services => services
            .AddSingleton(provider => SecretKeyDirectory.Load(provider.GetRequiredService<SecretKeyOptions>().KeyDirectory))
            .AddScoped<SecretStorage>());
        component.Check((services, _) =>
        {
            services.GetRequiredService<SecretEncryption>();
            return Task.CompletedTask;
        });
    }
}
