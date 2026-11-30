namespace Corfedo.Contracts.Identity;

/// <summary>Category scopes admitted by active public operations. Unknown scopes confer no permissions.</summary>
public static class ClientScopes
{
    public const string RepositoriesCodeRead = "corfedo:repositories:code:read";

    public const string RepositoriesDependenciesRead = "corfedo:repositories:dependencies:read";

    public const string RepositoriesSecurityRead = "corfedo:repositories:security:read";

    public const string AiInvoke = "corfedo:ai:invoke";

    public const string ContextsRead = "corfedo:tenant:contexts:read";

    public const string ContextsWrite = "corfedo:tenant:contexts:write";

    public const string WorkspaceContextsWrite = "corfedo:tenant:workspace-contexts:write";

    public static IReadOnlyList<string> All { get; } =
        [RepositoriesCodeRead, RepositoriesDependenciesRead, RepositoriesSecurityRead, AiInvoke, ContextsRead, ContextsWrite, WorkspaceContextsWrite];

    public static bool IsKnown(string capability) => All.Contains(capability);
}
