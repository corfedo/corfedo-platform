using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Web;

public static partial class WebApiEndpoints
{
    // Package usage, the package directory, package completion and a repository's dependencies. Package names and file paths travel as
    // query parameters.
    private static void MapDependencies(RouteGroupBuilder secured)
    {
        secured.MapGet("/packages", PackageDirectory).WithName("browserPackageDirectory");
        secured.MapGet("/packages/usage", PackageUsage).WithName("browserPackageUsage");
        secured.MapGet("/packages/uses", PackageUses).WithName("browserPackageUses");
        secured.MapGet("/packages/completions", PackageCompletions).WithName("browserPackageCompletions");
        secured.MapGet("/packages/most-used", MostUsedPackage).WithName("browserMostUsedPackage");
        secured.MapGet("/repositories/{repositoryId}/dependencies", RepositoryDependencies).WithName("browserRepositoryDependencies");
        secured.MapGet("/repositories/{repositoryId}/dependencies/projects", DependencyProjects).WithName("browserDependencyProjects");
        secured.MapGet("/repositories/{repositoryId}/dependencies/tree", DependencyTree).WithName("browserDependencyTree");
        secured.MapGet("/repositories/{repositoryId}/dependencies/matches", DependencyMatches).WithName("browserDependencyMatches");
        secured.MapGet("/repositories/{repositoryId}/dependencies/use", DependencyUse).WithName("browserDependencyUse");
    }

    // `q` is a prefix or substring of the package name; `findings` keeps packages with open or uncertain findings.
    private static async Task<Ok<BrowserPackageDirectoryPage>> PackageDirectory([FromQuery(Name = "q")] string? query, BrowserDependencyEcosystem? ecosystem,
        bool? findings, string? cursor, int? limit, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListPackageDirectoryRequest
        {
            Query = query, Ecosystem = ecosystem is { } value ? BrowserDependencyMapping.Ecosystem(value) : null, Findings = findings ?? false, Cursor = cursor,
            Limit = limit ?? 50
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserDependencyMapping.Directory(result));
    }

    // Origin and text select one version together; with a revision, the page must belong to it.
    private static async Task<Ok<BrowserPackageUsePage>> PackageUses(BrowserDependencyEcosystem ecosystem, string name, BrowserPackageOrigin? origin, string? text,
        string? revision, string? cursor, int? limit, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListPackageUsesRequest
        {
            Ecosystem = BrowserDependencyMapping.Ecosystem(ecosystem), Name = name,
            Origin = origin is { } value ? BrowserSearchMapping.Input<PackageOrigin>(value) : null, Text = text, Revision = revision, Cursor = cursor, Limit = limit ?? 50
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserDependencyMapping.Uses(result));
    }

    private static async Task<Ok<BrowserDependencyProjectPage>> DependencyProjects(string repositoryId, string? cursor, int? limit, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListDependencyProjectsRequest { RepositoryId = BrowserMapping.Revision(repositoryId), Cursor = cursor,
            Limit = limit ?? 200 }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserDependencyMapping.Projects(result));
    }

    // One level: an instance's requirements (`parent` with the `ancestor` instances above it), one group of the unreached instances, or
    // the project's top level.
    private static async Task<Ok<BrowserDependencyTreePage>> DependencyTree(string repositoryId, string revision, BrowserDependencyProjectKind project,
        string? path, int? parent, [FromQuery(Name = "ancestor")] int[]? ancestors, BrowserDependencyTreeGroup? group, string? cursor, int? limit,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListDependencyTreeRequest
        {
            RepositoryId = BrowserMapping.Revision(repositoryId), Revision = revision, Project = BrowserSearchMapping.Input<DependencyProjectKind>(project),
            Path = path, Parent = parent, Ancestors = ancestors ?? [],
            Group = group is { } g ? BrowserSearchMapping.Input<DependencyTreeGroup>(g) : null, Cursor = cursor, Limit = limit ?? 200
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserDependencyTreePage { Rows = result.Rows.Select(BrowserDependencyMapping.Row).ToArray(), NextCursor = result.NextCursor,
            Total = result.Total });
    }

    // `q` is a name substring; `vulnerable` needs SecurityRead.
    private static async Task<Ok<BrowserDependencyMatches>> DependencyMatches(string repositoryId, string revision, [FromQuery(Name = "q")] string? query,
        BrowserDependencyEcosystem? ecosystem, bool? vulnerable, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListDependencyMatchesRequest
        {
            RepositoryId = BrowserMapping.Revision(repositoryId), Revision = revision, Query = query,
            Ecosystem = ecosystem is { } value ? BrowserDependencyMapping.Ecosystem(value) : null, Vulnerable = vulnerable ?? false
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserDependencyMapping.Matches(result));
    }

    // A use is its file, package, origin and text, with the location and the ordinal of the revision it came from.
    private static async Task<Ok<BrowserDependencyUse>> DependencyUse(string repositoryId, string path, BrowserDependencyEcosystem ecosystem, string name,
        BrowserPackageOrigin origin, string text, string? location, int? ordinal, string? revision, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetDependencyUseRequest
        {
            RepositoryId = BrowserMapping.Revision(repositoryId), Path = path, Ecosystem = BrowserDependencyMapping.Ecosystem(ecosystem), Name = name,
            Origin = BrowserSearchMapping.Input<PackageOrigin>(origin), Text = text, Location = location, Ordinal = ordinal, Revision = revision
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserDependencyMapping.Use(result));
    }

    private static async Task<Ok<BrowserPackageUsage>> PackageUsage(BrowserDependencyEcosystem ecosystem, string name, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetPackageUsageRequest { Ecosystem = BrowserDependencyMapping.Ecosystem(ecosystem), Name = name },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserDependencyMapping.Usage(result));
    }

    // `q` is a name substring and `package` an exact canonical name with its ecosystem; `vulnerable` needs SecurityRead.
    private static async Task<Ok<BrowserRepositoryDependencyPage>> RepositoryDependencies(string repositoryId, [FromQuery(Name = "q")] string? query,
        BrowserDependencyEcosystem? ecosystem, string? package, string? version, BrowserDependencyDirectness? directness, bool? vulnerable,
        string? cursor, int? limit, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListRepositoryDependenciesRequest
        {
            RepositoryId = BrowserMapping.Revision(repositoryId), Query = query, Ecosystem = ecosystem is { } value ? BrowserDependencyMapping.Ecosystem(value) : null,
            Package = package, Version = version, Directness = directness is { } kind ? BrowserSearchMapping.Input<DependencyDirectness>(kind) : null,
            Vulnerable = vulnerable ?? false, Cursor = cursor, Limit = limit ?? 50
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserDependencyMapping.RepositoryDependencies(result));
    }

    // A prefix completes package names; a name completes that package's installed versions under an optional version prefix.
    private static async Task<Ok<BrowserPackageCompletions>> PackageCompletions(BrowserCompletionPurpose? purpose,
        BrowserDependencyEcosystem? ecosystem, string? prefix, string? name, string? versionPrefix, int? limit, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new CompletePackagesRequest
        {
            Purpose = purpose is { } value ? BrowserSearchMapping.Input<CompletionPurpose>(value) : default,
            Ecosystem = ecosystem is { } selected ? BrowserDependencyMapping.Ecosystem(selected) : null, Prefix = prefix, Name = name,
            VersionPrefix = name is null ? versionPrefix : versionPrefix ?? "", Limit = limit ?? 10
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserPackageCompletions { Suggestions = result.Suggestions.Select(BrowserDependencyMapping.Suggestion).ToArray(),
            HasMore = result.HasMore });
    }

    private static async Task<Ok<BrowserMostUsedPackage>> MostUsedPackage(HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetMostUsedPackageRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserMostUsedPackage { Package = result.Package is { } package ? BrowserDependencyMapping.Suggestion(package) : null,
            Repositories = result.Repositories });
    }
}
