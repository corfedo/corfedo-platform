using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Corfedo.Runtime.Hosting;

/// <summary>
/// Resolves authentication schemes that are not registered up front, such as the per-connection sign-in schemes. A component registers its
/// source; the process's scheme provider (<see cref="Composition.RequestAuthentication"/>) asks it for any name it does not know.
/// </summary>
public interface IAuthenticationSchemeSource
{
    /// <summary>The scheme named <paramref name="name"/>, or null when this source does not provide it.</summary>
    Task<AuthenticationScheme?> FindAsync(string name);
}

/// <summary>
/// The registered schemes, then the <see cref="IAuthenticationSchemeSource"/> registrations. Only an explicit default authenticates every
/// request: with a single registered scheme the framework would make it the automatic default, so reading the browser session before a sign-in
/// callback would make the callback renew it instead of starting a new one.
/// </summary>
internal sealed class RequestAuthenticationSchemes(IOptions<AuthenticationOptions> options, IEnumerable<IAuthenticationSchemeSource> sources)
    : AuthenticationSchemeProvider(options)
{
    private readonly AuthenticationOptions _options = options.Value;
    private readonly IAuthenticationSchemeSource[] _sources = sources.ToArray();

    public override Task<AuthenticationScheme?> GetDefaultAuthenticateSchemeAsync() =>
        (_options.DefaultAuthenticateScheme ?? _options.DefaultScheme) is { } name ? GetSchemeAsync(name) : Task.FromResult<AuthenticationScheme?>(null);

    public override async Task<AuthenticationScheme?> GetSchemeAsync(string name)
    {
        if (await base.GetSchemeAsync(name) is { } scheme) return scheme;
        foreach (var source in _sources)
            if (await source.FindAsync(name) is { } found) return found;
        return null;
    }
}
