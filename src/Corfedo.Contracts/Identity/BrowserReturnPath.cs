namespace Corfedo.Contracts.Identity;

public static class BrowserReturnPath
{
    public static void Validate(string path)
    {
        if (!IsValid(path)) throw new ArgumentException("Login return path must be an absolute local path.");
    }

    /// <summary>Whether <paramref name="path"/> is an absolute local path of at most 2,048 characters.</summary>
    public static bool IsValid(string? path) =>
        !string.IsNullOrEmpty(path) && path.Length <= 2048 && path[0] == '/'
        && !path.StartsWith("//", StringComparison.Ordinal) && !path.Contains('\\') && !path.Any(char.IsControl);

    /// <summary>
    /// The local path a failed browser sign-in returns to, carrying the reason in the <see cref="SignInFailure.Parameter"/> query parameter
    /// for the page to explain. A missing or invalid return path returns to the workspace root.
    /// </summary>
    public static string WithSignInFailure(string? path, string reason)
    {
        try
        {
            Validate(path ?? "");
        }
        catch (ArgumentException)
        {
            path = "/";
        }

        var fragment = path!.IndexOf('#');
        var (target, anchor) = fragment < 0 ? (path, "") : (path[..fragment], path[fragment..]);
        return $"{target}{(target.Contains('?') ? '&' : '?')}{SignInFailure.Parameter}={reason}{anchor}";
    }
}

/// <summary>Why a browser sign-in did not complete. The values are shown to the user as sentences and reveal no provider detail.</summary>
public static class SignInFailure
{
    public const string Parameter = "signin";
    /// <summary>The connection is disabled, no longer allowed for the workspace or not currently usable.</summary>
    public const string Unavailable = "unavailable";
    /// <summary>The identity provider returned an error, for example because the person cancelled or is not assigned to the application.</summary>
    public const string Refused = "refused";
    public const string Failed = "failed";
    /// <summary>The workspace's network allowlist does not include the address the sign-in came from.</summary>
    public const string NetworkNotAllowed = "network";
    /// <summary>The connection reads the person's groups, and the identity provider's groups claim was missing, malformed or incomplete.</summary>
    public const string Groups = "groups";

    /// <summary>The reason shown for a sign-in that failed with <paramref name="code"/>.</summary>
    public static string For(Execution.FailureCode code) => code == Execution.FailureCode.NetworkNotAllowed ? NetworkNotAllowed : Failed;
}
