namespace Corfedo.Contracts.Hosting;

public enum RequestHostKind
{
    /// <summary>The workspace's canonical host.</summary>
    Workspace,
    /// <summary>A previous host of the workspace: pages redirect to the canonical host, credentials issued under it stay valid.</summary>
    Alias,
    /// <summary>The workspace finder of a multi-tenant installation; it serves no workspace content.</summary>
    Finder,
    /// <summary>The public host of a single-tenant installation before setup has created its workspace; it serves only setup.</summary>
    Setup
}

/// <summary>
/// The configured public host a request addresses, resolved before authentication and stored as a request feature. Origins come
/// from configuration and stored slugs; the request host only selects among them and is never authority.
/// </summary>
public sealed record RequestHost
{
    public required RequestHostKind Kind { get; init; }
    /// <summary>The configured origin of the request host, with a trailing slash.</summary>
    public required Uri Origin { get; init; }
    /// <summary>The workspace of a workspace or alias host.</summary>
    public Guid? TenantId { get; init; }
    /// <summary>The workspace's canonical origin; equals <see cref="Origin"/> on the canonical host.</summary>
    public Uri? CanonicalOrigin { get; init; }

    public bool IsWorkspace => Kind is RequestHostKind.Workspace or RequestHostKind.Alias;

    /// <summary>The workspace of a workspace or alias host; other hosts never reach workspace routes.</summary>
    public Guid Tenant => TenantId ?? throw new InvalidOperationException("The request host is not a workspace host.");
}

/// <summary>Workspace origins under the installation's hosting configuration.</summary>
public interface IWorkspaceOrigins
{
    /// <summary>The origin of a workspace with the given canonical slug.</summary>
    Uri Origin(string slug);
    /// <summary>The canonical origin of the workspace with this slug or alias; null when no workspace has it.</summary>
    Uri? Find(string slug);
    /// <summary>The workspace finder of a multi-tenant installation; null for a single-tenant installation.</summary>
    Uri? FinderOrigin { get; }
}

/// <summary>OAuth identifiers of a workspace origin: the origin is the issuer; the API and MCP resources are paths below it.</summary>
public static class WorkspaceResources
{
    public const string ApiPath = "api";
    public const string McpPath = "mcp";

    public static Uri Issuer(Uri origin) => origin;
    public static Uri Api(Uri origin) => new(origin, ApiPath);
    public static Uri Mcp(Uri origin) => new(origin, McpPath);

    /// <summary>
    /// The channel of an exact workspace resource: an absolute, canonical https URI without query, fragment or user info whose path is the
    /// API or MCP path. Null for any other resource.
    /// </summary>
    public static Corfedo.Contracts.Execution.InvocationChannel? Channel(string resource) =>
        Uri.TryCreate(resource, UriKind.Absolute, out var uri) && uri.AbsoluteUri == resource && uri.Scheme == Uri.UriSchemeHttps
            && uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.UserInfo.Length == 0
            ? uri.AbsolutePath switch
            {
                "/" + ApiPath => Corfedo.Contracts.Execution.InvocationChannel.Api,
                "/" + McpPath => Corfedo.Contracts.Execution.InvocationChannel.Mcp,
                _ => null
            }
            : null;

    /// <summary>The same kind of resource on another origin of the workspace, or null for an unknown resource.</summary>
    public static Uri? Equivalent(string resource, Uri origin) =>
        Uri.TryCreate(resource, UriKind.Absolute, out var uri) ? uri.AbsolutePath switch
        {
            "/" + ApiPath => Api(origin),
            "/" + McpPath => Mcp(origin),
            _ => null
        } : null;
}
