using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Vulnerabilities;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Web;

public static partial class WebApiEndpoints
{
    // Security routes: the overview with its weekly trend and coverage, the open critical finding count, findings and their triage, repository coverage, advisories and
    // package findings. Package names travel as query parameters because they contain '/', '@' and ':'.
    private static void MapSecurity(RouteGroupBuilder secured)
    {
        secured.MapGet("/security/overview", SecurityOverview).WithName("browserSecurityOverview");
        secured.MapGet("/security/overview/trend", SecurityTrend).WithName("browserSecurityTrend");
        secured.MapGet("/security/overview/coverage", SecurityOverviewCoverage).WithName("browserSecurityOverviewCoverage");
        secured.MapGet("/security/critical-findings/count", CriticalFindingCount).WithName("browserCriticalFindingCount");
        secured.MapGet("/security/findings", SecurityFindings).WithName("browserSecurityFindings");
        secured.MapGet("/security/advisories", SecurityAdvisories).WithName("browserSecurityAdvisories");
        secured.MapGet("/security/advisories/{advisoryId}", SecurityAdvisory).WithName("browserSecurityAdvisory");
        secured.MapGet("/security/advisory-completions", SecurityAdvisoryCompletions).WithName("browserSecurityAdvisoryCompletions");
        secured.MapGet("/security/package-findings", SecurityPackageFindings).WithName("browserSecurityPackageFindings");
        secured.MapGet("/repositories/{repositoryId}/security/findings", RepositorySecurityFindings).WithName("browserRepositorySecurityFindings");
        secured.MapGet("/repositories/{repositoryId}/security/coverage", RepositorySecurityCoverage).WithName("browserRepositorySecurityCoverage");
        secured.MapGet("/repositories/{repositoryId}/security/findings/{findingId}", SecurityFinding).WithName("browserSecurityFinding");
        secured.MapPost("/repositories/{repositoryId}/security/findings/{findingId}/dismiss", DismissSecurityFinding).WithName("browserDismissSecurityFinding");
        secured.MapPost("/repositories/{repositoryId}/security/findings/{findingId}/reopen", ReopenSecurityFinding).WithName("browserReopenSecurityFinding");
    }

    private static async Task<Ok<BrowserSecurityOverview>> SecurityOverview(HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetSecurityOverviewRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSecurityMapping.Overview(result));
    }

    private static async Task<Ok<BrowserSecurityOverviewCoverage>> SecurityOverviewCoverage(HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetSecurityOverviewCoverageRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSecurityMapping.OverviewCoverage(result));
    }

    private static async Task<Ok<BrowserSecurityTrend>> SecurityTrend(BrowserSecurityTrendRange? range, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var request = range is { } value ? new GetSecurityTrendRequest { Range = BrowserSearchMapping.Input<SecurityTrendRange>(value) } : new GetSecurityTrendRequest();
        var result = await gateway.InvokeAsync(request, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSecurityMapping.Trend(result));
    }

    private static async Task<Ok<BrowserCriticalFindingCount>> CriticalFindingCount(HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new CountCriticalFindingsRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserCriticalFindingCount { OpenFindings = result.OpenFindings, Preparing = result.Preparing });
    }

    // States, severities and classifications repeat; an omitted list matches every value. A package filter needs its ecosystem, an
    // exact version its package, and an upgrade candidate its version.
    private static SecurityFindingFilter FindingFilter(string? query, BrowserFindingState[]? states, BrowserSecuritySeverity[]? severities,
        BrowserSecurityClassification[]? classifications, BrowserDependencyEcosystem? ecosystem, string? package, string? version, string? upgrade,
        string? advisory) => new()
    {
        Query = query, States = states?.Select(x => BrowserSearchMapping.Input<SecurityFindingState>(x)).ToArray() ?? [],
        Severities = severities?.Select(x => BrowserSearchMapping.Input<SecuritySeverity>(x)).ToArray() ?? [],
        Classifications = classifications?.Select(x => BrowserSearchMapping.Input<SecurityClassification>(x)).ToArray() ?? [],
        Ecosystem = ecosystem is { } value ? BrowserDependencyMapping.Ecosystem(value) : null, Package = package, Version = version,
        Upgrade = upgrade, Advisory = advisory
    };

    private static async Task<Ok<BrowserSecurityFindingPage>> SecurityFindings([FromQuery(Name = "q")] string? query,
        [FromQuery(Name = "state")] BrowserFindingState[]? states, [FromQuery(Name = "severity")] BrowserSecuritySeverity[]? severities,
        [FromQuery(Name = "classification")] BrowserSecurityClassification[]? classifications, string? repositoryId, BrowserDependencyEcosystem? ecosystem,
        string? package, string? version, string? upgrade, string? advisory, BrowserFindingSort? sort, string? cursor, int? limit, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListSecurityFindingsRequest
        {
            Filter = FindingFilter(query, states, severities, classifications, ecosystem, package, version, upgrade, advisory),
            RepositoryId = repositoryId is null ? null : BrowserMapping.Revision(repositoryId),
            Sort = sort is { } value ? BrowserSearchMapping.Input<SecurityFindingSort>(value) : SecurityFindingSort.Severity, Cursor = cursor, Limit = limit ?? 50
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserSecurityFindingPage { Findings = result.Findings.Select(BrowserSecurityMapping.Finding).ToArray(), NextCursor = result.NextCursor,
            Total = result.Total, TotalCapped = result.TotalCapped });
    }

    private static async Task<Ok<BrowserRepositorySecurityFindingPage>> RepositorySecurityFindings(string repositoryId,
        [FromQuery(Name = "q")] string? query, [FromQuery(Name = "state")] BrowserFindingState[]? states,
        [FromQuery(Name = "severity")] BrowserSecuritySeverity[]? severities, [FromQuery(Name = "classification")] BrowserSecurityClassification[]? classifications,
        BrowserDependencyEcosystem? ecosystem, string? package, string? version, string? upgrade, string? advisory, BrowserFindingSort? sort, string? cursor, int? limit, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListRepositorySecurityFindingsRequest
        {
            RepositoryId = BrowserMapping.Revision(repositoryId), Filter = FindingFilter(query, states, severities, classifications, ecosystem, package, version, upgrade, advisory),
            Sort = sort is { } value ? BrowserSearchMapping.Input<SecurityFindingSort>(value) : SecurityFindingSort.Severity, Cursor = cursor, Limit = limit ?? 50
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserRepositorySecurityFindingPage { Findings = result.Findings.Select(BrowserSecurityMapping.Finding).ToArray(),
            NextCursor = result.NextCursor, Total = result.Total, TotalCapped = result.TotalCapped, Coverage = BrowserSecurityMapping.Coverage(result.Coverage) });
    }

    private static async Task<Ok<BrowserRepositorySecurityCoverage>> RepositorySecurityCoverage(string repositoryId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetRepositorySecurityCoverageRequest { RepositoryId = BrowserMapping.Revision(repositoryId) },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSecurityMapping.Coverage(result.Coverage));
    }

    private static async Task<Ok<BrowserSecurityFindingDetail>> SecurityFinding(string repositoryId, string findingId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetSecurityFindingRequest { RepositoryId = BrowserMapping.Revision(repositoryId),
            FindingId = BrowserMapping.Revision(findingId) }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSecurityMapping.Detail(result));
    }

    private static async Task<Ok<BrowserFindingTriaged>> DismissSecurityFinding(string repositoryId, string findingId, BrowserFindingDismiss request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new DismissVulnerabilityFindingRequest { RepositoryId = BrowserMapping.Revision(repositoryId),
            FindingId = BrowserMapping.Revision(findingId), ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision),
            Reason = BrowserSearchMapping.Input<VulnerabilityDismissalReason>(request.Reason), Comment = request.Comment },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserFindingTriaged { FindingId = BrowserMapping.Revision(result.FindingId), Revision = BrowserMapping.Revision(result.Revision) });
    }

    private static async Task<Ok<BrowserFindingTriaged>> ReopenSecurityFinding(string repositoryId, string findingId, BrowserFindingReopen request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ReopenVulnerabilityFindingRequest { RepositoryId = BrowserMapping.Revision(repositoryId),
            FindingId = BrowserMapping.Revision(findingId), ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision) },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserFindingTriaged { FindingId = BrowserMapping.Revision(result.FindingId), Revision = BrowserMapping.Revision(result.Revision) });
    }

    // The cursor is the next page's group ID. Ecosystem and package list every advisory with an affected entry for the package.
    private static async Task<Ok<BrowserAdvisoryPage>> SecurityAdvisories([FromQuery(Name = "q")] string? query,
        [FromQuery(Name = "severity")] BrowserSecuritySeverity[]? severities, bool? affected, BrowserDependencyEcosystem? ecosystem, string? package,
        string? cursor, int? limit, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListSecurityAdvisoriesRequest
        {
            Query = query, Severities = severities?.Select(x => BrowserSearchMapping.Input<SecuritySeverity>(x)).ToArray() ?? [], AffectedOnly = affected ?? false,
            Ecosystem = ecosystem is { } value ? BrowserDependencyMapping.Ecosystem(value) : null, Package = package,
            Cursor = cursor, Limit = limit ?? 50
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserAdvisoryPage { Advisories = result.Advisories.Select(BrowserSecurityMapping.Row).ToArray(),
            NextCursor = result.NextCursor, Total = result.Total, TotalCapped = result.TotalCapped });
    }

    // Any member record ID or alias identifies the group.
    private static async Task<Ok<BrowserAdvisory>> SecurityAdvisory(string advisoryId, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetSecurityAdvisoryRequest { Advisory = advisoryId }, WebApiSecurity.Authority(context),
            cancellationToken);
        return TypedResults.Ok(BrowserSecurityMapping.Advisory(result));
    }

    private static async Task<Ok<BrowserAdvisoryCompletions>> SecurityAdvisoryCompletions(BrowserCompletionPurpose? purpose, string? prefix,
        int? limit, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new CompleteSecurityAdvisoriesRequest
        {
            Purpose = purpose is { } value ? BrowserSearchMapping.Input<Corfedo.Contracts.Dependencies.CompletionPurpose>(value) : default, Prefix = prefix,
            Limit = limit ?? 10
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserAdvisoryCompletions
        {
            Suggestions = result.Suggestions.Select(x => new BrowserAdvisorySuggestion { DisplayId = x.DisplayId, MatchedToken = x.MatchedToken, Title = x.Title,
                Marker = x.Marker is { } marker ? BrowserSearchMapping.As<BrowserAdvisoryMarker>(marker) : null }).ToArray(),
            HasMore = result.HasMore, NotCurrent = BrowserSecurityMapping.States(result.NotCurrent)
        });
    }

    private static async Task<Ok<BrowserPackageFindings>> SecurityPackageFindings(BrowserDependencyEcosystem ecosystem, string name,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetPackageFindingsRequest { Ecosystem = BrowserDependencyMapping.Ecosystem(ecosystem), Name = name },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSecurityMapping.PackageFindings(result));
    }
}
