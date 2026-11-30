using Corfedo.Contracts.Execution;

namespace Corfedo.Features.Sources.Forge;

/// <summary>Parses pasted repository references for list rules. No network access.</summary>
public static class ForgeReferences
{
    /// <summary>
    /// The full repository name of one reference: a name (<c>owner/repository</c>), a host-qualified name
    /// (<c>github.com/owner/repository</c>) or an https URL. The host, when given, must be the connection origin's host. Without a
    /// scheme, a first segment that contains a dot is read as a host. A trailing slash and <c>.git</c> are ignored; segments are
    /// percent-decoded. <paramref name="path"/> maps URL path segments to name segments (Azure DevOps drops <c>_git</c>).
    /// </summary>
    public static string Parse(string origin, string text, int minimumSegments, int maximumSegments, Action<string>? validate = null,
        Func<string[], string[]?>? path = null)
    {
        var value = text?.Trim() ?? "";
        if (value.Length is 0 or > 2048 || value.Any(char.IsControl) || value.Contains('\\')) throw Invalid();
        var root = new Uri(origin);
        string rest;
        if (value.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0
                || url.Query.Length != 0 || url.Fragment.Length != 0 || value.Contains('?') || value.Contains('#') || !SameHost(url, root))
                throw Invalid();
            rest = url.AbsolutePath;
        }
        else
        {
            var first = value.Split('/')[0];
            if (first.Contains('.') || first.Contains(':'))
            {
                if (!string.Equals(first, root.Authority, StringComparison.OrdinalIgnoreCase)) throw Invalid();
                rest = value[first.Length..];
            }
            else rest = value;
        }
        rest = rest.Trim('/');
        if (rest.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) rest = rest[..^4];
        string[] segments;
        try
        {
            segments = rest.Split('/').Select(Uri.UnescapeDataString).ToArray();
        }
        catch (UriFormatException)
        {
            throw Invalid();
        }
        segments = path is null ? segments : path(segments) ?? throw Invalid();
        if (segments.Length < minimumSegments || segments.Length > maximumSegments
            || segments.Any(x => x.Length is 0 or > 256 || x is "." or ".." || x.Any(c => char.IsControl(c) || c is '/' or '\\') || x.Trim() != x))
            throw Invalid();
        var name = string.Join('/', segments);
        if (name.Length > 512) throw Invalid();
        validate?.Invoke(name);
        return name;
    }

    private static bool SameHost(Uri url, Uri root) => string.Equals(url.IdnHost, root.IdnHost, StringComparison.OrdinalIgnoreCase) && url.Port == root.Port;
    private static OperationFailure Invalid() => new(FailureCode.InvalidArgument, "The repository reference is not a repository name or URL on this connection's origin.");
}
