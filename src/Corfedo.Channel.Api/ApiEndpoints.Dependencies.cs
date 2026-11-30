using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Tools.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Dep = Corfedo.Contracts.Dependencies;
using Vul = Corfedo.Contracts.Vulnerabilities;

namespace Corfedo.Channel.Api;

// Dependency and security reads. Requests name repositories, resolved among those the endpoint's permission covers. Reads with a tool form
// answer Accept: text/plain with the text the tools return. A repository's dependency list and a finding also send their coverage state in
// X-Corfedo-Coverage, so a text answer carries it too.
public static partial class ApiEndpoints
{
    private const RepositoryPermissions Dependencies = RepositoryPermissions.MetadataRead | RepositoryPermissions.DependenciesRead;
    private const RepositoryPermissions Security = RepositoryPermissions.MetadataRead | RepositoryPermissions.SecurityRead;

    /// <summary>The operations whose 200 response also has a text/plain form.</summary>
    internal static readonly string[] TextOperations =
        ["listDependencies", "completePackages", "listPackageUses", "listSecurityFindings", "getSecurityFinding", "listAdvisories", "getAdvisory"];

    internal const string CoverageHeader = "X-Corfedo-Coverage";

    private static void MapDependencyReads(RouteGroupBuilder group)
    {
        group.MapPost("/dependencies", async (HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct) =>
        {
            OnlyQuery(http);
            if (MissingScope(http, Dependencies, ClientScopes.RepositoriesDependenciesRead) is { } missing) return missing;
            var request = await ReadAsync<ListDependencies>(http, ct);
            var repository = await ResolveAsync(http, gateway, request.Repository, RepositoryPermissions.DependenciesRead, ct);
            var result = await gateway.InvokeAsync(ApiMapping.ToApplication(request, repository.RepositoryId), Authority(http), ct);
            var page = ApiMapping.ToPublic(repository.Name, result);
            Coverage(http, page.State);
            return Text(http) ? PlainText(ToolText.Dependencies(repository.Name, Corfedo.Tools.Revisions.Short(result.Commit), result, null))
                : Results.Json(page, ApiJson.Options);
        }).WithName("listDependencies").Accepts<ListDependencies>("application/json", "*/*").Produces<DependencyPage>();
        group.MapPost("/packages/complete", async (HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct) =>
        {
            OnlyQuery(http);
            if (MissingScope(http, Dependencies, ClientScopes.RepositoriesDependenciesRead) is { } missing) return missing;
            var body = await ReadAsync<CompletePackages>(http, ct);
            var result = await gateway.InvokeAsync(ApiMapping.ToApplication(body), Authority(http), ct);
            return Text(http) ? PlainText(ToolText.Packages(result.Suggestions, result.HasMore, result.Coverage)) : Results.Json(ApiMapping.ToPublic(result), ApiJson.Options);
        }).WithName("completePackages").Accepts<CompletePackages>("application/json", "*/*").Produces<PackageCompletions>();
        group.MapPost("/packages/usage", async (HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct) =>
        {
            OnlyQuery(http);
            if (MissingScope(http, Dependencies, ClientScopes.RepositoriesDependenciesRead) is { } missing) return missing;
            var body = await ReadAsync<GetPackageUsage>(http, ct);
            var result = await gateway.InvokeAsync(ApiMapping.ToApplication(body), Authority(http), ct);
            return Results.Json(ApiMapping.ToPublic(result), ApiJson.Options);
        }).WithName("getPackageUsage").Accepts<GetPackageUsage>("application/json", "*/*").Produces<PackageUsage>();
        group.MapPost("/packages/uses", async (HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct) =>
        {
            OnlyQuery(http);
            if (MissingScope(http, Dependencies, ClientScopes.RepositoriesDependenciesRead) is { } missing) return missing;
            var request = await ReadAsync<ListPackageUses>(http, ct);
            var application = ApiMapping.ToApplication(request);
            var result = await gateway.InvokeAsync(application, Authority(http), ct);
            return Text(http) ? PlainText(ToolText.Package(application.Ecosystem, PackageNames(request.Ecosystem, request.Name), null, result, null, result.NextCursor))
                : Results.Json(ApiMapping.ToPublic(result), ApiJson.Options);
        }).WithName("listPackageUses").Accepts<ListPackageUses>("application/json", "*/*").Produces<PackageUsePage>();
    }

    private static void MapSecurityReads(RouteGroupBuilder group)
    {
        group.MapPost("/security/findings", async (HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct) =>
        {
            OnlyQuery(http);
            if (MissingScope(http, Security, ClientScopes.RepositoriesSecurityRead) is { } missing) return missing;
            var request = await ReadAsync<ListSecurityFindings>(http, ct);
            var repository = request.Repository is { } name ? await ResolveAsync(http, gateway, name, RepositoryPermissions.SecurityRead, ct) : null;
            var result = await gateway.InvokeAsync(ApiMapping.ToApplication(request, repository?.RepositoryId), Authority(http), ct);
            return Text(http) ? PlainText(ToolText.Findings(result.Findings, null, repository?.Name, null, result.NextCursor, result.Total, result.TotalCapped))
                : Results.Json(ApiMapping.ToPublic(result), ApiJson.Options);
        }).WithName("listSecurityFindings").Accepts<ListSecurityFindings>("application/json", "*/*").Produces<SecurityFindingPage>();
        group.MapPost("/security/finding", async (HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct) =>
        {
            OnlyQuery(http);
            if (MissingScope(http, Security, ClientScopes.RepositoriesSecurityRead) is { } missing) return missing;
            var request = await ReadAsync<GetSecurityFinding>(http, ct);
            var finding = ApiNumbers.Int64(request.FindingId);
            var repository = await ResolveAsync(http, gateway, request.Repository, RepositoryPermissions.SecurityRead, ct);
            var result = await gateway.InvokeAsync(new Vul.GetSecurityFindingRequest { RepositoryId = repository.RepositoryId, FindingId = finding }, Authority(http), ct);
            var detail = ApiMapping.ToPublic(result);
            Coverage(http, detail.CoverageState);
            return Text(http) ? PlainText(ToolText.Finding(result, null, null)) : Results.Json(detail, ApiJson.Options);
        }).WithName("getSecurityFinding").Accepts<GetSecurityFinding>("application/json", "*/*").Produces<SecurityFindingDetail>();
        group.MapPost("/security/package-findings", async (HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct) =>
        {
            OnlyQuery(http);
            if (MissingScope(http, Security, ClientScopes.RepositoriesSecurityRead) is { } missing) return missing;
            var body = await ReadAsync<ListPackageFindings>(http, ct);
            var result = await gateway.InvokeAsync(ApiMapping.ToApplication(body), Authority(http), ct);
            return Results.Json(ApiMapping.ToPublic(result), ApiJson.Options);
        }).WithName("listPackageFindings").Accepts<ListPackageFindings>("application/json", "*/*").Produces<PackageFindings>();
        group.MapPost("/security/advisories", async (HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway, CancellationToken ct) =>
        {
            OnlyQuery(http);
            if (MissingScope(http, Security, ClientScopes.RepositoriesSecurityRead) is { } missing) return missing;
            var body = await ReadAsync<ListAdvisories>(http, ct);
            var result = await gateway.InvokeAsync(ApiMapping.ToApplication(body), Authority(http), ct);
            var page = ApiMapping.ToPublic(result);
            return Text(http) ? PlainText(ToolText.Advisories(result.Advisories, null, page.NextCursor, result.Total, result.TotalCapped)) : Results.Json(page, ApiJson.Options);
        }).WithName("listAdvisories").Accepts<ListAdvisories>("application/json", "*/*").Produces<AdvisoryPage>();
        group.MapGet("/security/advisories/{advisoryId}", async (string advisoryId, HttpContext http, [FromKeyedServices(PlatformRole.Api)] IGateway gateway,
            CancellationToken ct) =>
        {
            OnlyQuery(http);
            if (MissingScope(http, Security, ClientScopes.RepositoriesSecurityRead) is { } missing) return missing;
            var result = await gateway.InvokeAsync(new Vul.GetSecurityAdvisoryRequest { Advisory = advisoryId }, Authority(http), ct);
            return Text(http) ? PlainText(ToolText.Advisory(result, null, null)) : Results.Json(ApiMapping.ToPublic(result), ApiJson.Options);
        }).WithName("getAdvisory").Produces<Advisory>();
    }

    private static async Task<ResolvedRepository> ResolveAsync(HttpContext http, IGateway gateway, string name, RepositoryPermissions permission,
        CancellationToken ct) =>
        string.IsNullOrWhiteSpace(name) ? throw ApiNumbers.Invalid()
            : (await gateway.InvokeAsync(new ResolveRepositoriesRequest { Addresses = [new Corfedo.Contracts.Search.RepositoryNameSelector { Name = name }], Permission = permission },
                Authority(http), ct)).Addresses[0];

    private static IResult? MissingScope(HttpContext http, RepositoryPermissions required, string scope) =>
        (Authority(http).Permissions.Repository & required) == required ? null
            : ApiErrors.Typed(http, "missing_scope", $"The credential lacks the scope {scope}.", StatusCodes.Status403Forbidden, scope);

    private static string PackageNames(DependencyEcosystem ecosystem, string name) =>
        Dep.PackageNames.Token(ApiMapping.Enum<Dep.DependencyEcosystem>(ecosystem)) + "/" + name;

    // Text when the client prefers text/plain to JSON; JSON stays the default.
    private static bool Text(HttpContext http)
    {
        var accept = http.Request.GetTypedHeaders().Accept;
        double Quality(string type) => accept.Where(x => x.MediaType.Equals(type, StringComparison.OrdinalIgnoreCase)).Select(x => x.Quality ?? 1).DefaultIfEmpty(0).Max();
        return Quality("text/plain") > Quality("application/json");
    }

    private static IResult PlainText(string text) => Results.Text(text, "text/plain; charset=utf-8");

    // The enum label as the JSON body writes it.
    private static void Coverage<T>(HttpContext http, T state) where T : struct, Enum =>
        http.Response.Headers[CoverageHeader] = System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(state.ToString());
}
