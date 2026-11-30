using System.Runtime.InteropServices;
using Corfedo.Contracts.Authorization;
using Corfedo.Features.Search.State;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Search;
using Corfedo.Contracts.Execution;
using Corfedo.Features.Search.Reads;

namespace Corfedo.Features.Search.Scope;

public sealed class LookupScopeNamesHandler(ReadAuthority reader,
    ReadAdmission admission, ReadExecutionOptions limits, ICurrentActor caller) : IOperationHandler<LookupScopeNamesRequest, LookupScopeNamesResponse>
{
    public async ValueTask<LookupScopeNamesResponse> Handle(LookupScopeNamesRequest request, CancellationToken ct)
    {
        using var budget = new ReadBudget(limits, null, null, ct);
        using var place = await admission.EnterAsync(caller.TenantId, caller.ActorId, budget);
        try
        {
            var (_, initial) = await reader.ReadPermittedAsync(budget.Token, RepositoryPermissions.MetadataRead);
            var remaining = (long)Math.Min(budget.MaximumWorkUnits, (ulong)RepositoryScopeResolution.MaximumMatchWork);
            var candidates = Select(initial, request, budget, ref remaining);
            var (_, current) = await reader.ReadPermittedAsync(budget.Token, RepositoryPermissions.MetadataRead);
            // Confirmation may rename/remove candidates but cannot add newly authorized identities to this response.
            var matches = Select(current, request, budget, ref remaining, candidates);
            budget.Check();
            return new() { Matches = matches.AsReadOnly() };
        }
        catch (OperationCanceledException)
        {
            budget.Check();
            throw;
        }
    }

    private static List<ScopeNameSuggestion> Select(RepositoryEntitlements snapshot, LookupScopeNamesRequest request,
        ReadBudget budget, ref long work, IReadOnlyList<ScopeNameSuggestion>? original = null)
    {
        var repositories = original?.OfType<RepositoryNameSuggestion>().Select(x => x.RepositoryId).ToHashSet();
        var contexts = original?.OfType<ContextNameSuggestion>().Select(x => x.ContextId).ToHashSet();
        var result = new List<ScopeNameSuggestion>(request.Limit + 1);
        var visited = 0;
        if (request.Target is ScopeNameTarget.Repositories or ScopeNameTarget.All)
            foreach (var repository in snapshot.Names)
            {
                // The prefix matches the canonical or the current name; suggestions carry the canonical name. Names of repositories gone
                // from their forge resolve to nothing, so they are not suggested.
                if (repository.Gone) continue;
                var canonical = repository.CanonicalName;
                Check(canonical, request, budget, ref work, ref visited);
                if (repositories is not null && !repositories.Contains(repository.RepositoryId)
                    || !canonical.StartsWith(request.Prefix, StringComparison.OrdinalIgnoreCase)
                    && !repository.Name.StartsWith(request.Prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (!Uri.TryCreate(repository.ForgeOrigin, UriKind.Absolute, out var origin) || origin.Host.Length == 0)
                    throw new OperationFailure(FailureCode.Unavailable, "Repository name metadata is unavailable.");
                Add(new RepositoryNameSuggestion { RepositoryId = repository.RepositoryId, Name = canonical,
                    Provider = repository.Provider, ForgeHost = origin.IdnHost });
            }
        if (request.Target is ScopeNameTarget.Contexts or ScopeNameTarget.All)
        {
            // A workspace context whose name a personal context also has is not what the name resolves to.
            var personal = snapshot.Contexts.Where(x => x.Owner == SavedContextOwner.Personal).Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var context in snapshot.Contexts)
            {
                Check(context.Name, request, budget, ref work, ref visited);
                if (contexts is not null && !contexts.Contains(context.ContextId)
                    || context.Owner == SavedContextOwner.Workspace && personal.Contains(context.Name)
                    || !context.Name.StartsWith(request.Prefix, StringComparison.OrdinalIgnoreCase)) continue;
                Add(new ContextNameSuggestion { ContextId = context.ContextId, Name = context.Name, Owner = context.Owner });
            }
        }
        if (request.Target is ScopeNameTarget.Owners)
        {
            var owners = original?.OfType<OwnerNameSuggestion>().Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // org: compares namespaces case-insensitively, so spellings that differ only in case are one owner, named by its ordinal-first spelling.
            var found = new Dictionary<string, (string Name, int Repositories)>(StringComparer.OrdinalIgnoreCase);
            foreach (var repository in snapshot.Names)
            {
                var owner = repository.Namespace;
                Check(owner, request, budget, ref work, ref visited);
                if (owner.Length == 0 || owners is not null && !owners.Contains(owner)
                    || !owner.StartsWith(request.Prefix, StringComparison.OrdinalIgnoreCase)) continue;
                ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(found, owner, out var exists);
                entry = exists ? (StringComparer.Ordinal.Compare(owner, entry.Name) < 0 ? owner : entry.Name, entry.Repositories + 1) : (owner, 1);
            }
            foreach (var (name, count) in found.Values) Add(new OwnerNameSuggestion { Name = name, RepositoryCount = count });
        }
        return result;

        void Add(ScopeNameSuggestion suggestion)
        {
            // Keep only the bounded best prefix suggestions; never sort/materialize every catalogue match.
            var position = result.BinarySearch(suggestion, SuggestionOrder);
            result.Insert(position < 0 ? ~position : position, suggestion);
            if (result.Count > request.Limit) result.RemoveAt(result.Count - 1);
        }
    }

    private static void Check(string name, LookupScopeNamesRequest request, ReadBudget budget, ref long remaining, ref int visited)
    {
        if (visited++ % 128 == 0) budget.Check();
        RepositoryScopeResolution.Spend(ref remaining, (Math.Max(name.Length, request.Prefix.Length) + 1) * 8);
    }
    private static readonly IComparer<ScopeNameSuggestion> SuggestionOrder = Comparer<ScopeNameSuggestion>.Create((a, b) =>
    {
        var order = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        if (order == 0) order = StringComparer.Ordinal.Compare(a.Name, b.Name);
        if (order != 0) return order;
        if (a is RepositoryNameSuggestion left && b is RepositoryNameSuggestion right)
        {
            order = StringComparer.Ordinal.Compare(left.Provider, right.Provider);
            if (order == 0) order = StringComparer.Ordinal.Compare(left.ForgeHost, right.ForgeHost);
            return order == 0 ? left.RepositoryId.CompareTo(right.RepositoryId) : order;
        }
        if (a is ContextNameSuggestion context && b is ContextNameSuggestion other) return context.ContextId.CompareTo(other.ContextId);
        return a is RepositoryNameSuggestion ? -1 : 1;
    });
}
