using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;

namespace Corfedo.Tools.Catalog;

/// <summary>
/// Resolves a repository name as tools take it to the repository's identity and canonical name, among the repositories the caller has the
/// permission on. A name that matches none or several fails with readable candidates, which the tool call reports as unresolved.
/// </summary>
internal static class RepositoryNames
{
    public static async Task<ResolvedRepository> ResolveAsync(IGateway gateway, string name, RepositoryPermissions permission, InvocationAuthority authority,
        CancellationToken cancellationToken) =>
        (await gateway.InvokeAsync(new ResolveRepositoriesRequest
        {
            Addresses = [new RepositoryNameSelector { Name = name }],
            Permission = permission
        }, authority, cancellationToken)).Addresses[0];
}
