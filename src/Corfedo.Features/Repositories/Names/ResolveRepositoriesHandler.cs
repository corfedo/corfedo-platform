using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.Scope;
using Corfedo.Features.Search.State;

namespace Corfedo.Features.Repositories.Names;

/// <summary>Resolves named repositories and saved contexts within the caller's current set with the requested permission and usable
/// contexts.</summary>
public sealed class ResolveRepositoriesHandler(ReadAuthority reader, ReadAdmission admission, ReadExecutionOptions limits, ICurrentActor caller)
    : IOperationHandler<ResolveRepositoriesRequest, ResolveRepositoriesResponse>
{
    public async ValueTask<ResolveRepositoriesResponse> Handle(ResolveRepositoriesRequest request, CancellationToken ct)
    {
        using var budget = new ReadBudget(limits, null, null, ct);
        using var place = await admission.EnterAsync(caller.TenantId, caller.ActorId, budget);
        try
        {
            var (_, permitted) = await reader.ReadPermittedAsync(budget.Token, RepositoryPermissions.MetadataRead | request.Permission);
            var work = RepositoryScopeResolution.MaximumMatchWork;
            var response = new ResolveRepositoriesResponse
            {
                Selection = Select(permitted.Names, request.Selection, ref work),
                ContextIds = Contexts(permitted.Contexts, request.Contexts, ref work),
                Addresses = Address(permitted.Names, request.Addresses, ref work)
            };
            budget.Check();
            return response;
        }
        catch (OperationCanceledException)
        {
            budget.Check();
            throw;
        }
    }

    private static IReadOnlyList<ResolvedRepository> Select(IReadOnlyList<AuthorizedRepositoryName> authorized, IReadOnlyList<RepositorySelector> selectors,
        ref long work)
    {
        if (selectors.Count == 0) return [];
        var selection = new RepositoryScopeResolution.Selection(selectors);
        selection.ResolveNames(authorized, ref work);
        List<ResolvedRepository> selected = [];
        foreach (var repository in authorized)
        {
            RepositoryScopeResolution.Spend(ref work, 1);
            if (selection.Matches(repository, ref work)) selected.Add(Resolved(repository));
        }
        // An unmatched name fails with similar names, as a single address does.
        if (selection.Ignored.FirstOrDefault() is { } ignored)
            throw ignored is RepositoryNameSelector { Provider: null } name ? RepositoryNameMatch.NotFound(authorized, name.Name, ref work)
                : new OperationFailure(FailureCode.RepositoryNotFound, "A selector matches no available repository.");
        return selected.AsReadOnly();
    }

    private static IReadOnlyList<Guid> Contexts(IReadOnlyList<OwnedRepositoryContext> usable, IReadOnlyList<SavedContextSelector> selectors, ref long work)
    {
        List<Guid> ids = [];
        foreach (var selector in selectors)
        {
            var context = selector.ContextId is { } id ? usable.FirstOrDefault(x => x.ContextId == id) : SavedContextNames.Find(usable, selector.Name!, ref work);
            if (context is null) throw new OperationFailure(FailureCode.NotFound, "A selected saved context does not exist.");
            if (!ids.Contains(context.ContextId)) ids.Add(context.ContextId);
        }
        return ids.AsReadOnly();
    }

    private static IReadOnlyList<ResolvedRepository> Address(IReadOnlyList<AuthorizedRepositoryName> authorized, IReadOnlyList<RepositorySelector> addresses,
        ref long work)
    {
        var resolved = new ResolvedRepository[addresses.Count];
        for (var index = 0; index < addresses.Count; index++)
            resolved[index] = Resolved(addresses[index] switch
            {
                RepositoryIdSelector id => CodeAddressing.Repository(authorized, null, id.RepositoryId),
                RepositoryNameSelector { Provider: null } name => RepositoryNameMatch.Single(authorized, name.Name, ref work),
                _ => throw new OperationFailure(FailureCode.InvalidArgument, "Address a repository by identifier or name.")
            });
        return resolved;
    }

    private static ResolvedRepository Resolved(AuthorizedRepositoryName repository) => new() { RepositoryId = repository.RepositoryId, Name = repository.CanonicalName };
}
