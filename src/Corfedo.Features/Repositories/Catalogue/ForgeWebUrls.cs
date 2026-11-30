using Corfedo.Contracts.Repositories;
using Corfedo.Data.Entities.Catalog;

namespace Corfedo.Features.Repositories.Catalogue;

/// <summary>Forge web URLs of repositories and repository files. A result is always an absolute http or https URL, or null.</summary>
internal static class ForgeWebUrls
{
    // The repository's web page. Null for providers without a known web view and for values that cannot form a safe URL: an origin
    // that is not a plain http or https URI, or an empty, "." or ".." name segment.
    public static string? Repository(ForgeProvider provider, string forgeOrigin, string name)
    {
        if (Root(forgeOrigin) is not { } root || Escape(name) is not { } repository) return null;
        return provider switch
        {
            ForgeProvider.GitHub or ForgeProvider.GitLab or ForgeProvider.BitbucketCloud or ForgeProvider.Gitea or ForgeProvider.Forgejo => $"{root}/{repository}",
            ForgeProvider.AzureDevOps when name.Split('/') is [var organization, var project, var repo] =>
                $"{root}/{Uri.EscapeDataString(organization)}/{Uri.EscapeDataString(project)}/_git/{Uri.EscapeDataString(repo)}",
            _ => null
        };
    }

    // File URL patterns: {commit} takes a full commit SHA and {path} the file path with each segment escaped; Lines adds the anchor
    // or parameters for the 1-based inclusive line range {start}–{end}. Null as for Repository.
    public static RepositoryFileWebUrl? File(ForgeProvider provider, string forgeOrigin, string name)
    {
        if (Root(forgeOrigin) is not { } root || Escape(name) is not { } repository) return null;
        (string File, string Lines)? forms = provider switch
        {
            ForgeProvider.GitHub => ($"{root}/{repository}/blob/{{commit}}/{{path}}", "#L{start}-L{end}"),
            ForgeProvider.GitLab => ($"{root}/{repository}/-/blob/{{commit}}/{{path}}", "#L{start}-{end}"),
            ForgeProvider.BitbucketCloud => ($"{root}/{repository}/src/{{commit}}/{{path}}", "#lines-{start}:{end}"),
            ForgeProvider.Gitea or ForgeProvider.Forgejo => ($"{root}/{repository}/src/commit/{{commit}}/{{path}}", "#L{start}-L{end}"),
            // Azure DevOps names are organization/project/repository; the web view addresses the file and lines by query parameters.
            ForgeProvider.AzureDevOps when name.Split('/') is [var organization, var project, var repo] =>
                ($"{root}/{Uri.EscapeDataString(organization)}/{Uri.EscapeDataString(project)}/_git/{Uri.EscapeDataString(repo)}?path=/{{path}}&version=GC{{commit}}",
                    "&line={start}&lineEnd={end}&lineStartColumn=1&lineEndColumn=1&lineStyle=plain&_a=contents"),
            _ => null
        };
        return forms is var (file, lines) ? new() { File = file, Lines = file + lines } : null;
    }

    private static string? Root(string forgeOrigin) =>
        Uri.TryCreate(forgeOrigin, UriKind.Absolute, out var origin) && origin.Scheme is "https" or "http"
            && origin.UserInfo.Length == 0 && origin.Query.Length == 0 && origin.Fragment.Length == 0 ? origin.AbsoluteUri.TrimEnd('/') : null;

    private static string? Escape(string value)
    {
        var segments = value.Split('/');
        return segments.Any(x => x is "" or "." or "..") ? null : string.Join('/', segments.Select(Uri.EscapeDataString));
    }
}
