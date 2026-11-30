using System.Globalization;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Paging;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.Scope;
using Corfedo.Features.Search.State;

namespace Corfedo.Features.Repositories.Names;

/// <summary>
/// Repository choices from the authorization snapshot: repositories the caller holds the requested permission on whose canonical name contains
/// the query. A page keeps the best matches after the cursor in a bounded sorted buffer, so it never sorts the whole catalogue, and counts
/// every match and those before the cursor. A repository's ref, commit and commit date come from the routing snapshot's serving build.
/// </summary>
public sealed class RepositoryChoicesHandler(ReadAuthority reader, RoutingStore routing, ReadAdmission admission, ReadExecutionOptions limits,
    ICurrentActor caller)
    : IOperationHandler<ListRepositoryChoicesRequest, ListRepositoryChoicesResponse>
{
    private const string Listing = "repository-choices";

    public async ValueTask<ListRepositoryChoicesResponse> Handle(ListRepositoryChoicesRequest request, CancellationToken ct)
    {
        var query = request.Query ?? "";
        var permission = ((ulong)request.Permission).ToString(CultureInfo.InvariantCulture);
        var position = KeysetPosition<long>.ReadKeyed(request.Cursor, Listing, permission + ":" + query);
        var after = position is null ? null : new RepositoryNamePage.Entry { Name = position.Key!, RepositoryId = position.Id };
        using var budget = new ReadBudget(limits, null, null, ct);
        using var place = await admission.EnterAsync(caller.TenantId, caller.ActorId, budget);
        try
        {
            var (_, identifiable) = await reader.ReadPermittedAsync(budget.Token, RepositoryPermissions.MetadataRead);
            var (_, readable) = await reader.ReadPermittedAsync(budget.Token, RepositoryPermissions.CodeRead);
            var listed = request.Permission switch
            {
                RepositoryPermissions.MetadataRead => identifiable,
                RepositoryPermissions.CodeRead => readable,
                var other => (await reader.ReadPermittedAsync(budget.Token, other)).Item2
            };
            var remaining = (long)Math.Min(budget.MaximumWorkUnits, (ulong)RepositoryScopeResolution.MaximumMatchWork);
            var page = new List<RepositoryNamePage.Entry>(request.Limit + 2);
            var visited = 0;
            long total = 0, start = 0;
            foreach (var repository in listed.Names)
            {
                if (visited++ % 128 == 0) budget.Check();
                if (repository.Gone) continue;
                var name = repository.CanonicalName;
                RepositoryScopeResolution.Spend(ref remaining, (name.Length + query.Length + 1) * 8);
                if (!name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                var entry = new RepositoryNamePage.Entry { Name = name, RepositoryId = repository.RepositoryId, Repository = repository };
                total++;
                if (after is not null && RepositoryNamePage.Order.Compare(entry, after) <= 0)
                {
                    start++;
                    continue;
                }

                RepositoryNamePage.Insert(page, entry, request.Limit + 1);
            }

            budget.Check();
            var shown = page.Take(request.Limit).ToArray();
            var routes = routing.Capture(caller.TenantId);
            return new()
            {
                Repositories = shown.Select(x => Choice(x, readable.RepositoryIds, routes.Repositories.GetValueOrDefault(x.RepositoryId)?.Serving)).ToArray(),
                NextCursor = page.Count > request.Limit
                    ? new KeysetPosition<long> { Key = shown[^1].Name, Id = shown[^1].RepositoryId }.Write(Listing, permission + ":" + query) : null,
                Total = total, Start = start
            };
        }
        catch (OperationCanceledException)
        {
            budget.Check();
            throw;
        }
    }

    private static RepositoryChoice Choice(RepositoryNamePage.Entry entry, IReadOnlyList<long> codeReadable, CachedBuildRoute? serving) => new()
    {
        RepositoryId = entry.RepositoryId, Name = entry.Name, Provider = entry.Repository!.Provider, ForgeHost = RepositoryNamePage.ForgeHost(entry.Repository.ForgeOrigin),
        CodeReadable = RepositoryNamePage.Permitted(codeReadable, entry.RepositoryId), IndexedRef = serving?.Ref, Commit = serving?.Commit,
        CommittedAt = serving?.CommittedAt
    };
}
