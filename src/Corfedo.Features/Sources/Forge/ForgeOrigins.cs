using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;

namespace Corfedo.Features.Sources.Forge;

/// <summary>
/// Forge origins entered with a connection. An origin is <c>https://host[:port]</c> with a DNS host name; IP literals and
/// localhost are rejected, names resolving to private addresses are not. The API base follows from the provider and origin.
/// </summary>
/// <param name="apiBase">Replaces the derived API base; only test composition sets it.</param>
public sealed class ForgeOrigins(Func<ForgeProvider, string, string>? apiBase = null)
{
    private const string GitHubCom = "https://github.com", GitLabCom = "https://gitlab.com", BitbucketOrg = "https://bitbucket.org",
        AzureDevOpsCom = "https://dev.azure.com";

    /// <summary>The provider's canonical origin with its API base, or an invalid-argument failure the connection form can show.</summary>
    public ForgeOrigin Get(ForgeProvider provider, string origin)
    {
        var canonical = Canonical(origin);
        var derived = provider switch
        {
            ForgeProvider.GitHub => canonical == GitHubCom ? "https://api.github.com/" : canonical + "/api/v3/",
            ForgeProvider.GitLab => canonical + "/api/v4/",
            ForgeProvider.Gitea or ForgeProvider.Forgejo => canonical + "/api/v1/",
            // Authenticated REST is served under /a/.
            ForgeProvider.Gerrit => canonical + "/a/",
            ForgeProvider.BitbucketCloud when canonical == BitbucketOrg => "https://api.bitbucket.org/2.0/",
            ForgeProvider.AzureDevOps when canonical == AzureDevOpsCom => "https://dev.azure.com/",
            ForgeProvider.BitbucketCloud or ForgeProvider.AzureDevOps => throw Invalid("This provider connects only to its cloud service."),
            _ => throw Invalid("This forge provider does not support connections.")
        };
        return new(provider, canonical, apiBase?.Invoke(provider, canonical) ?? derived);
    }

    /// <summary>The provider's cloud origin, used when a new connection names none; Gitea, Forgejo and Gerrit require an origin.</summary>
    public ForgeOrigin Default(ForgeProvider provider) => Get(provider, provider switch
    {
        ForgeProvider.GitHub => GitHubCom,
        ForgeProvider.GitLab => GitLabCom,
        ForgeProvider.BitbucketCloud => BitbucketOrg,
        ForgeProvider.AzureDevOps => AzureDevOpsCom,
        _ => throw Invalid("Enter the server's https address, for example https://git.example.com.")
    });

    /// <summary>Whether the origin is the provider's cloud service rather than a self-hosted server.</summary>
    public static bool Cloud(ForgeProvider provider, string origin) => (provider, Canonical(origin)) is (ForgeProvider.GitHub, GitHubCom)
        or (ForgeProvider.GitLab, GitLabCom) or (ForgeProvider.BitbucketCloud, BitbucketOrg) or (ForgeProvider.AzureDevOps, AzureDevOpsCom);

    /// <summary>Lower-case scheme and IDN host, the port only when it is not 443, and no trailing slash.</summary>
    public static string Canonical(string origin)
    {
        var text = origin?.Trim() ?? "";
        // Uri removes dot segments, so the path is checked on the text: nothing or a single slash follows the authority.
        var path = text.Length > 8 ? text.IndexOf('/', 8) : -1;
        // An origin is at most 512 characters.
        if (text.Length > 512 || !text.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || !Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || (path >= 0 && path != text.Length - 1) || uri.Port < 1)
        {
            throw Invalid("Enter the server's https address without a path, for example https://git.example.com.");
        }
        var host = uri.IdnHost.ToLowerInvariant();
        if (uri.HostNameType != UriHostNameType.Dns || host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal) || host.EndsWith('.'))
            throw Invalid("IP addresses and localhost are not accepted. Use the server's DNS name.");
        return uri.IsDefaultPort ? "https://" + host : $"https://{host}:{uri.Port}";
    }

    private static OperationFailure Invalid(string message) => new(FailureCode.InvalidArgument, message);
}

public sealed class ForgeOrigin
{
    public ForgeProvider Provider { get; }
    public string Origin { get; }
    public Uri ApiBase { get; }

    public ForgeOrigin(ForgeProvider provider, string origin, string apiBase)
    {
        var root = SecureUri(origin);
        var api = SecureUri(apiBase);
        if (root.AbsolutePath != "/" || !api.AbsolutePath.EndsWith('/')
            || api.AbsolutePath.Contains('%') || api.AbsolutePath.Contains("//", StringComparison.Ordinal))
            throw new ArgumentException("Forge origins have no path; API bases require a canonical trailing slash.");
        Provider = provider;
        Origin = root.GetLeftPart(UriPartial.Authority);
        ApiBase = api;
    }
    private static Uri SecureUri(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("Forge destinations require credential-free HTTPS URLs.");
        return uri;
    }
}
