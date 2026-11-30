using Corfedo.Contracts.Execution;
using Corfedo.Tools.Arguments;
using Corfedo.Tools.Catalog;
using Corfedo.Tools.Code;
using Corfedo.Tools.Dependencies;
using Corfedo.Tools.Search;
using Corfedo.Tools.Security;

namespace Corfedo.Tools;

/// <summary>
/// Executes a catalog tool call through the Gateway with the caller's authority. Tools take repository names, and results carry each item's
/// canonical repository name and a short commit revision, which later reads accept to pin the revision. Failures other than unread and
/// unresolved results are <see cref="OperationFailure"/>s; argument failures carry a message the model can correct the call from.
/// </summary>
public static class ToolCalls
{
    public static async Task<ToolResult> CallAsync(IGateway gateway, string name, string arguments, InvocationAuthority authority,
        CancellationToken cancellationToken)
    {
        try
        {
            return name switch
            {
                ToolCatalog.ListRepositories => await RepositoryTool.ListAsync(gateway, Read<ListRepositoriesArguments>(arguments), authority, cancellationToken),
                ToolCatalog.SearchCode => await SearchTool.SearchAsync(gateway, Read<SearchCodeArguments>(arguments), authority, cancellationToken),
                ToolCatalog.FindUsages => await UsagesTool.FindAsync(gateway, Read<FindUsagesArguments>(arguments), authority, cancellationToken),
                ToolCatalog.ReadFile when Read<ReadFileArguments>(arguments) is var read =>
                    await Named(read.Repository, () => FileTool.ReadAsync(gateway, read, authority, cancellationToken)),
                ToolCatalog.ListTree when Read<ListTreeArguments>(arguments) is var list =>
                    await Named(list.Repository, () => TreeTool.ListAsync(gateway, list, authority, cancellationToken)),
                ToolCatalog.ListDependencies when Read<ListDependenciesArguments>(arguments) is var list =>
                    await Named(list.Repository, () => DependencyTools.ListAsync(gateway, list, authority, cancellationToken)),
                ToolCatalog.FindPackage => await DependencyTools.FindAsync(gateway, Read<FindPackageArguments>(arguments), authority, cancellationToken),
                ToolCatalog.ListSecurityFindings when Read<ListSecurityFindingsArguments>(arguments) is var list =>
                    await Named(list.Repository, () => SecurityTools.ListFindingsAsync(gateway, list, authority, cancellationToken)),
                ToolCatalog.GetSecurityFinding when Read<GetSecurityFindingArguments>(arguments) is var get =>
                    await Named(get.Repository, () => SecurityTools.GetFindingAsync(gateway, get, authority, cancellationToken)),
                ToolCatalog.ListAdvisories => await SecurityTools.ListAdvisoriesAsync(gateway, Read<ListAdvisoriesArguments>(arguments), authority, cancellationToken),
                ToolCatalog.GetAdvisory => await SecurityTools.GetAdvisoryAsync(gateway, Read<GetAdvisoryArguments>(arguments), authority, cancellationToken),
                _ => throw new OperationFailure(FailureCode.InvalidArgument, $"{name} is not a tool.")
            };
        }
        catch (OperationFailure failure) when (failure.Code is FailureCode.RepositoryNotFound or FailureCode.AmbiguousRepository)
        {
            return Unresolved(null, failure);
        }
    }

    private static T Read<T>(string arguments) where T : class => ToolArguments.Read<T>(arguments);

    private static async Task<ToolResult> Named(string? name, Func<Task<ToolResult>> call)
    {
        try
        {
            return await call();
        }
        catch (OperationFailure failure) when (failure.Code is FailureCode.RepositoryNotFound or FailureCode.AmbiguousRepository)
        {
            return Unresolved(name, failure);
        }
    }

    private static ToolUnresolved Unresolved(string? name, OperationFailure failure) =>
        new() { Ambiguous = failure.Code == FailureCode.AmbiguousRepository, Name = name, Candidates = failure.Candidates };
}
