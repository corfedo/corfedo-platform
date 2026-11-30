using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Runtime.Security.Composition;

/// <summary>Certificate files registered by the components that load them.</summary>
public static class CertificateFiles
{
    /// <summary>Registers the certificate file configured at <paramref name="key"/> with its <paramref name="usage"/>.</summary>
    public static void Add(IContributorBuilder component, string usage, string key)
    {
        component.MultipleAllowed<CertificateFile>();
        component.Services(services => services.AddSingleton(new CertificateFile { Usage = usage, Key = key }));
    }
}
