using System.Buffers;
using Corfedo.Contracts.Execution;

namespace Corfedo.Contracts.Access;

/// <summary>
/// Tenant slug rules: 2–40 lowercase ASCII letters, digits and single hyphens, starting and ending with a letter or digit, so every
/// slug is a valid DNS label. Reserved slugs cannot be used by any tenant.
/// </summary>
public static class TenantSlugs
{
    public const int MinimumLength = 2;
    public const int MaximumLength = 40;

    /// <summary>
    /// Infrastructure and product names under the base domain. Installations reserve their own additional names in
    /// <c>Hosting:ReservedSlugs</c>; every name with its own DNS record under the base domain must be reserved.
    /// </summary>
    public static IReadOnlySet<string> Reserved { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "www", "api", "app", "admin", "auth", "login", "mcp", "static", "assets", "status", "docs", "mail", "blog", "help", "support",
        "security", "id", "identity", "sso", "oauth", "setup", "signin", "signup", "account", "accounts", "billing", "console", "dashboard",
        "cdn", "smtp", "webmail", "autodiscover", "autoconfig", "dev", "staging", "clients"
    };

    private static readonly SearchValues<char> Allowed = SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789-");

    /// <summary>Whether the value has the slug format; the reserved list is checked separately.</summary>
    public static bool IsWellFormed(string? value) =>
        value is { Length: >= MinimumLength and <= MaximumLength } && !value.AsSpan().ContainsAnyExcept(Allowed)
        && value[0] != '-' && value[^1] != '-' && !value.Contains("--", StringComparison.Ordinal);

    public static bool IsValid(string? value) => IsWellFormed(value) && !Reserved.Contains(value!);

    public static void Validate(string? value)
    {
        if (!IsValid(value))
            throw new OperationFailure(FailureCode.InvalidArgument,
                "A tenant slug has 2–40 lowercase letters, digits and single hyphens, starts and ends with a letter or digit, and is not reserved.");
    }
}
