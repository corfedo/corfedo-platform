using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Corfedo.Identity.OAuth.Issuer.Interaction;

/// <summary>A capability the consent page offers as a checkbox, with its label and hint.</summary>
public sealed record ConsentCapability
{
    public required string Scope { get; init; }
    public required string Label { get; init; }
    public required string Hint { get; init; }
}

/// <summary>
/// The capabilities a person chooses on the consent page. Every requested capability is offered and checked by default; the
/// connection holds only the checked ones. <c>offline_access</c> is not a choice and stays with the grant when requested.
/// </summary>
public static class ConsentCapabilities
{
    private static readonly ConsentCapability[] Known =
    [
        new() { Scope = ClientScopes.RepositoriesCodeRead, Label = "Search and read code", Hint = "Search code and read files." },
        new() { Scope = ClientScopes.RepositoriesDependenciesRead, Label = "Dependencies", Hint = "Packages these repositories use and where they are used." },
        new() { Scope = ClientScopes.RepositoriesSecurityRead, Label = "Security findings", Hint = "Vulnerabilities found in their dependencies and the advisories behind them." },
        new() { Scope = ClientScopes.AiInvoke, Label = "Ask Corfedo AI", Hint = "Answers use the workspace’s AI budget." },
        new() { Scope = ClientScopes.ContextsRead, Label = "Read saved contexts", Hint = "Your and the workspace’s named repository lists." },
        new() { Scope = ClientScopes.ContextsWrite, Label = "Manage your saved contexts", Hint = "Create, change and delete your own contexts." },
        new() { Scope = ClientScopes.WorkspaceContextsWrite, Label = "Manage workspace contexts", Hint = "Only when your role allows it." }
    ];

    /// <summary>The requested capabilities in display order.</summary>
    public static IReadOnlyList<ConsentCapability> Offered(IReadOnlyList<string> requested) =>
        Known.Where(x => requested.Contains(x.Scope, StringComparer.Ordinal)).ToArray();

    /// <summary>The scopes to grant: the chosen capabilities, which must be requested, and <c>offline_access</c> when requested.</summary>
    public static IReadOnlyList<string> Grant(IReadOnlyList<string> requested, IReadOnlyList<string> chosen)
    {
        if (chosen.Distinct(StringComparer.Ordinal).Count() != chosen.Count
            || chosen.Any(x => !ClientScopes.IsKnown(x) || !requested.Contains(x, StringComparer.Ordinal)))
            throw new OperationFailure(FailureCode.InvalidArgument, "The permission choice is invalid.");
        if (chosen.Count == 0) throw new OperationFailure(FailureCode.InvalidArgument, "Choose at least one permission.");
        return requested.Where(x => x == Scopes.OfflineAccess || chosen.Contains(x, StringComparer.Ordinal)).ToArray();
    }
}
