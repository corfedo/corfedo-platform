using Corfedo.Identity.OAuth;
using Corfedo.Identity.OAuth.Keys;
using Corfedo.Runtime.Configuration;
using Corfedo.Troupe;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Identity.Composition;

/// <summary>
/// The OAuth keys and lifetimes (<c>Identity:OAuth</c>) of this process: the issuer's key set when the issuer is composed here, otherwise the
/// issuer's public verification keys (<c>Identity:OAuth:VerificationKeySetFile</c>). Keeps protocol logs redacted.
/// </summary>
public sealed class OAuthKeyMaterial : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Settings<OAuthSettings>();
        component.ReadsConfigurationUnless<OAuthIssuer>("Identity:OAuth:VerificationKeySetFile");
        component.Services(services =>
        {
            services.AddSingleton(p => p.GetRequiredService<IComposition>().Includes<OAuthIssuer>()
                ? OAuthKeys.LoadIssuer(p.GetRequiredService<IConfiguration>()) : OAuthKeys.LoadValidation(p.GetRequiredService<IConfiguration>()));
            OAuthLogs.Redact(services);
        });
        component.Check((services, _) => { services.GetRequiredService<OAuthOptions>(); return Task.CompletedTask; });
    }
}
