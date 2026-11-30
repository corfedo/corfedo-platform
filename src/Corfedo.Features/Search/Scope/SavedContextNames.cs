using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Features.Search.State;

namespace Corfedo.Features.Search.Scope;

/// <summary>
/// Finds a caller's saved context by name, case-insensitively: its personal context of that name, else the workspace context of that name.
/// Each owner holds at most one context per name, so a name never matches two contexts of one owner.
/// </summary>
internal static class SavedContextNames
{
    public const int MaximumNameLength = 200;

    public static OwnedRepositoryContext? Find(IReadOnlyList<OwnedRepositoryContext> contexts, string name, ref long remaining)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaximumNameLength || name.Any(char.IsControl))
            throw new OperationFailure(FailureCode.InvalidArgument, "A bounded saved context name is required.");
        OwnedRepositoryContext? found = null;
        foreach (var context in contexts)
        {
            RepositoryScopeResolution.Spend(ref remaining, Math.Max(name.Length, context.Name.Length));
            if (!name.Equals(context.Name, StringComparison.OrdinalIgnoreCase)) continue;
            if (context.Owner == SavedContextOwner.Personal) return context;
            found ??= context;
        }
        return found;
    }
}
