using Corfedo.Data.Context;
using Corfedo.Identity.ClientConnections;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Identity.Composition;

/// <summary>
/// The OAuth framework stores over the product context and the collaborators that revoke connections through them. Required wherever an
/// operation uses the framework managers: the issuer, token validation and the Gateway that owns the management handlers. Carries no signing
/// keys and no protocol server.
/// </summary>
public sealed class OAuthStores : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<ProductDatabase>();
        component.Services(Register);
    }

    /// <summary>
    /// The store registrations over the <see cref="CorfedoDbContext"/>, <c>AuditLog</c> and <see cref="TimeProvider"/> the process provides; operator
    /// commands that run without composition register them with their system-scoped context.
    /// </summary>
    public static void Register(IServiceCollection services)
    {
        services.AddScoped<ClientConnectionRevocation>().AddScoped<MemberCredentialRevocation>().AddScoped<MemberCredentialRemoval>();
        services.AddOpenIddict().AddCore(core =>
        {
            core.DisableEntityCaching();
            core.UseEntityFrameworkCore().UseDbContext<CorfedoDbContext>().ReplaceDefaultEntities<Guid>().DisableBulkOperations();
        });
    }
}
