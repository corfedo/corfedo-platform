using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.Scope;
using Corfedo.Features.Search.State;

namespace Corfedo.Features.Repositories.Names;

/// <summary>Finds the repository a page address names among the repositories the caller can identify, with the candidates of an ambiguous
/// name.</summary>
public sealed class FindRepositoryHandler(ReadAuthority reader, ReadAdmission admission, ReadExecutionOptions limits, ICurrentActor caller)
    : IOperationHandler<FindRepositoryRequest, FindRepositoryResponse>
{
    public async ValueTask<FindRepositoryResponse> Handle(FindRepositoryRequest request, CancellationToken ct)
    {
        using var budget = new ReadBudget(limits, null, null, ct);
        using var place = await admission.EnterAsync(caller.TenantId, caller.ActorId, budget);
        try
        {
            var (_, identifiable) = await reader.ReadPermittedAsync(budget.Token, RepositoryPermissions.MetadataRead);
            var work = RepositoryScopeResolution.MaximumMatchWork;
            var found = RepositoryNameMatch.Find(identifiable.Names, request.Name, ref work);
            budget.Check();
            if (found.Match is { } match) return new() { Repository = Resolved(match) };
            if (found.Ambiguous) return new() { Candidates = [.. found.Matches.Select(Resolved)] };
            throw RepositoryNameMatch.NotFound(identifiable.Names, request.Name, ref work);
        }
        catch (OperationCanceledException)
        {
            budget.Check();
            throw;
        }
    }

    private static ResolvedRepository Resolved(AuthorizedRepositoryName repository) => new() { RepositoryId = repository.RepositoryId, Name = repository.CanonicalName };
}
