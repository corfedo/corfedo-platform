using Corfedo.Runtime.Hosting;
using System.Collections.Concurrent;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Snapshots;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Corfedo.Identity.SignIn;

/// <summary>How a connection scheme signs in: through the working revision, a test of the candidate, or a recovery verification through the
/// working revision.</summary>
internal enum SignInSchemeKind { Working, Test, Verify }

/// <summary>
/// The OIDC schemes of stored connections: <c>oidc:{connection}</c> for the working revision of an enabled connection,
/// <c>oidc-test:{connection}</c> for the candidate revision and <c>oidc-verify:{connection}</c> for a recovery verification through the
/// working revision of an enabled connection. Resolving a scheme reads the connection trust snapshot; when the configuration
/// changed, the scheme's cached options are dropped so the next handler is built from the new revision. Each entry owns its discovery and
/// JWKS configuration manager, kept while the issuer is unchanged.
/// </summary>
public sealed class SignInSchemeRegistry(SnapshotStore<Guid, SignInConnectionTrust> trust, IOptionsMonitorCache<OpenIdConnectOptions> cache, IssuerHttp http)
{
    private const string WorkingPrefix = "oidc:";
    private const string TestPrefix = "oidc-test:";
    private const string VerifyPrefix = "oidc-verify:";
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    internal sealed record Entry
    {
        public required OidcTrustConfiguration Configuration { get; init; }
        public required Guid TenantId { get; init; }
        public required SignInSchemeKind Kind { get; init; }
        public required ConfigurationManager<OpenIdConnectConfiguration> Metadata { get; init; }
    }

    internal IssuerHttp Http => http;

    /// <summary>The connection and the scheme's kind, or null for names that are not connection schemes.</summary>
    internal static (Guid Connection, SignInSchemeKind Kind)? Parse(string name) =>
        name.StartsWith(TestPrefix, StringComparison.Ordinal) && Guid.TryParseExact(name[TestPrefix.Length..], "N", out var tested) ? (tested, SignInSchemeKind.Test)
        : name.StartsWith(VerifyPrefix, StringComparison.Ordinal) && Guid.TryParseExact(name[VerifyPrefix.Length..], "N", out var verified) ? (verified, SignInSchemeKind.Verify)
        : name.StartsWith(WorkingPrefix, StringComparison.Ordinal) && Guid.TryParseExact(name[WorkingPrefix.Length..], "N", out var working) ? (working, SignInSchemeKind.Working)
        : null;

    /// <summary>Whether the scheme currently has a configuration; refreshes the held entry from the snapshot.</summary>
    public async Task<bool> ResolveAsync(string name, CancellationToken cancellationToken)
    {
        if (Parse(name) is not var (connection, kind)) return false;
        var value = await trust.GetAsync(connection, cancellationToken);
        var configuration = kind == SignInSchemeKind.Test ? value?.Candidate : value is { State: SignInConnectionState.Enabled } ? value.Working : null;
        if (configuration is null)
        {
            if (_entries.TryRemove(name, out _)) cache.TryRemove(name);
            return false;
        }
        if (_entries.TryGetValue(name, out var held) && ReferenceEquals(held.Configuration, configuration)) return true;
        var metadata = held is not null && held.Configuration.Issuer == configuration.Issuer ? held.Metadata
            : new ConfigurationManager<OpenIdConnectConfiguration>(configuration.Issuer.TrimEnd('/') + "/.well-known/openid-configuration",
                new OpenIdConnectConfigurationRetriever(), new HttpDocumentRetriever(http.Client) { RequireHttps = true });
        _entries[name] = new() { Configuration = configuration, TenantId = value!.TenantId, Kind = kind, Metadata = metadata };
        cache.TryRemove(name);
        return true;
    }

    internal Entry? Get(string name) => _entries.GetValueOrDefault(name);
}

/// <summary>Resolves connection schemes on demand; they are never listed as request handlers, so request cost does not grow with
/// connections.</summary> <summary>The per-connection sign-in schemes, resolved from the connection trust snapshot when a request names
/// one.</summary>
internal sealed class SignInSchemeSource(SignInSchemeRegistry schemes) : IAuthenticationSchemeSource
{
    private static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(10);

    public async Task<AuthenticationScheme?> FindAsync(string name)
    {
        if (SignInSchemeRegistry.Parse(name) is null) return null;
        using var timeout = new CancellationTokenSource(ResolveTimeout);
        return await schemes.ResolveAsync(name, timeout.Token) ? new AuthenticationScheme(name, null, typeof(OpenIdConnectHandler)) : null;
    }
}

internal sealed class SignInSchemeOptions(SignInSchemeRegistry schemes, IDataProtectionProvider protection) : IConfigureNamedOptions<OpenIdConnectOptions>
{
    public void Configure(OpenIdConnectOptions options) { }

    public void Configure(string? name, OpenIdConnectOptions options)
    {
        if (name is null || schemes.Get(name) is not { } entry) return;
        OidcAuthentication.Configure(options, entry.Configuration, entry.TenantId, entry.Kind, schemes.Http);
        options.ConfigurationManager = entry.Metadata;
        if (OidcAuthentication.StatePrefix(entry.Kind) is { } prefix)
            options.StateDataFormat = new TestStateFormat(new PropertiesDataFormat(protection.CreateProtector(typeof(OpenIdConnectHandler).FullName!, name, "v1")), prefix);
    }
}

/// <summary>Protects a test or verification sign-in's state like the framework does and marks it with the scheme's prefix.</summary>
internal sealed class TestStateFormat(ISecureDataFormat<AuthenticationProperties> inner, string prefix) : ISecureDataFormat<AuthenticationProperties>
{
    public string Protect(AuthenticationProperties data) => prefix + inner.Protect(data);
    public string Protect(AuthenticationProperties data, string? purpose) => prefix + inner.Protect(data, purpose);
    public AuthenticationProperties? Unprotect(string? protectedText) => Unprotect(protectedText, null);
    public AuthenticationProperties? Unprotect(string? protectedText, string? purpose) =>
        protectedText is not null && protectedText.StartsWith(prefix, StringComparison.Ordinal)
            ? inner.Unprotect(protectedText[prefix.Length..], purpose) : null;
}
