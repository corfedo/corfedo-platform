using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Sources;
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
    // A list rule at the contract's bounds: every entry at its maximum length with each character JSON-escaped (six bytes as \uXXXX),
    // and the other fields.
    internal const long DiscoveryRuleRequestBytes =
        SaveDiscoveryRuleRequest.MaximumListedRepositories * (SaveDiscoveryRuleRequest.MaximumRepositoryLength * 6L + 3) + 16 * 1024;

    // Source routes: forge connections, discovery, the repository directory and per-repository index configuration and builds.
    private static void MapSources(RouteGroupBuilder secured)
    {
        secured.MapGet("/forge-connections", ForgeConnections).WithName("browserForgeConnections");
        secured.MapPost("/forge-connections", CreateForgeConnection).WithName("browserCreateForgeConnection");
        secured.MapGet("/forge-connections/{connectionId:guid}", ForgeConnection).WithName("browserForgeConnection");
        secured.MapPost("/forge-connections/{connectionId:guid}", ChangeForgeConnection).WithName("browserChangeForgeConnection");
        secured.MapPost("/forge-connections/{connectionId:guid}/test", TestForgeConnection).WithName("browserTestForgeConnection");
        secured.MapPost("/forge-connections/{connectionId:guid}/delete", DeleteForgeConnection).WithName("browserDeleteForgeConnection");
        secured.MapPost("/forge-connections/{connectionId:guid}/sync", SaveForgeSync).WithName("browserSaveForgeSync");
        secured.MapPost("/forge-connections/{connectionId:guid}/sync/requests", RequestForgeSync).WithName("browserRequestForgeSync");
        secured.MapGet("/discovery-rules", DiscoveryRules).WithName("browserDiscoveryRules");
        secured.MapPost("/discovery-rules", CreateDiscoveryRule).WithName("browserCreateDiscoveryRule")
            .WithMetadata(new RequestSizeLimitAttribute(DiscoveryRuleRequestBytes));
        secured.MapPost("/discovery-rules/preview", PreviewDiscoveryRule).WithName("browserPreviewDiscoveryRule");
        secured.MapPost("/discovery-rules/{ruleId:guid}", ChangeDiscoveryRule).WithName("browserChangeDiscoveryRule")
            .WithMetadata(new RequestSizeLimitAttribute(DiscoveryRuleRequestBytes));
        secured.MapPost("/discovery-rules/{ruleId:guid}/delete", DeleteDiscoveryRule).WithName("browserDeleteDiscoveryRule");
        secured.MapGet("/discovery-rules/{ruleId:guid}/entries", DiscoveryRuleEntries).WithName("browserDiscoveryRuleEntries");
        secured.MapGet("/sync-activity", SyncActivity).WithName("browserSyncActivity");
        secured.MapGet("/sync-activity/{runId:guid}", SyncRun).WithName("browserSyncRun");
        secured.MapGet("/repositories", RepositoryDirectory).WithName("browserRepositoryDirectory");
        secured.MapGet("/repositories/summary", RepositoryDirectorySummary).WithName("browserRepositoryDirectorySummary");
        secured.MapGet("/repository-lookup", RepositoryLookup).WithName("browserRepositoryLookup");
        secured.MapGet("/repositories/{repositoryId}", Repository).WithName("browserRepository");
        secured.MapGet("/repositories/{repositoryId}/readme", RepositoryReadmeRead).WithName("browserRepositoryReadme");
        secured.MapGet("/repositories/{repositoryId}/index-configuration", IndexConfiguration).WithName("browserIndexConfiguration");
        secured.MapPost("/repositories/{repositoryId}/index-configuration", UpdateIndexConfiguration).WithName("browserUpdateIndexConfiguration");
        secured.MapPost("/repositories/{repositoryId}/indexing", SetRepositoryIndexing).WithName("browserSetRepositoryIndexing");
        secured.MapGet("/repositories/{repositoryId}/connections", RepositoryConnections).WithName("browserRepositoryConnections");
        secured.MapPost("/repositories/{repositoryId}/delete", DeleteRepository).WithName("browserDeleteRepository");
        secured.MapGet("/repositories/{repositoryId}/builds", IndexBuilds).WithName("browserIndexBuilds");
        secured.MapPost("/repositories/{repositoryId}/builds", RequestIndexBuild).WithName("browserRequestIndexBuild");
        secured.MapGet("/repositories/{repositoryId}/builds/{buildId:guid}", IndexBuild).WithName("browserIndexBuild");
    }

    private static async Task<Ok<BrowserForgeConnections>> ForgeConnections(HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListForgeConnectionsRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserForgeConnections { Connections = result.Connections.Select(BrowserSourceMapping.Connection).ToArray() });
    }

    private static Task<Ok<BrowserForgeConnection>> CreateForgeConnection(BrowserForgeConnectionSave request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken) => SaveForgeConnection(null, request, context, gateway, cancellationToken);

    private static Task<Ok<BrowserForgeConnection>> ChangeForgeConnection(Guid connectionId, BrowserForgeConnectionSave request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken) => SaveForgeConnection(connectionId, request, context, gateway, cancellationToken);

    private static async Task<Ok<BrowserForgeConnection>> SaveForgeConnection(Guid? connectionId, BrowserForgeConnectionSave request,
        HttpContext context, IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(BrowserSourceMapping.Save(connectionId, request), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSourceMapping.Connection(result.Connection));
    }

    private static async Task<Ok<BrowserForgeConnection>> ForgeConnection(Guid connectionId, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetForgeConnectionRequest { ForgeConnectionId = connectionId },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSourceMapping.Connection(result.Connection));
    }

    private static async Task<Ok<BrowserForgeConnectionTest>> TestForgeConnection(Guid connectionId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new TestForgeConnectionRequest { ForgeConnectionId = connectionId },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserForgeConnectionTest { Succeeded = result.Succeeded, ErrorCategory = BrowserSourceMapping.Category(result.ErrorCategory),
            Connection = BrowserSourceMapping.Connection(result.Connection) });
    }

    private static async Task<Ok<BrowserForgeConnectionDeleted>> DeleteForgeConnection(Guid connectionId, BrowserForgeConnectionDelete request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new DeleteForgeConnectionRequest { ForgeConnectionId = connectionId,
            ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision) }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserForgeConnectionDeleted { RemovedRuleCount = result.RemovedRuleCount, RemovedRunCount = result.RemovedRunCount,
            RemovedDiscoveryLinkCount = result.RemovedDiscoveryLinkCount, RemovedRepositoryLinkCount = result.RemovedRepositoryLinkCount });
    }

    private static async Task<Ok<BrowserDiscoveryRules>> DiscoveryRules(HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListDiscoveryRulesRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserDiscoveryRules { Rules = result.Rules.Select(BrowserSourceMapping.Rule).ToArray() });
    }

    private static Task<Ok<BrowserDiscoveryRule>> CreateDiscoveryRule(BrowserDiscoveryRuleSave request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken) => SaveDiscoveryRule(null, request, context, gateway, cancellationToken);

    private static Task<Ok<BrowserDiscoveryRule>> ChangeDiscoveryRule(Guid ruleId, BrowserDiscoveryRuleSave request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken) => SaveDiscoveryRule(ruleId, request, context, gateway, cancellationToken);

    private static async Task<Ok<BrowserDiscoveryRule>> SaveDiscoveryRule(Guid? ruleId, BrowserDiscoveryRuleSave request, HttpContext context,
        IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new SaveDiscoveryRuleRequest { RuleId = ruleId, ExpectedRevision = BrowserMapping.RevisionOrZero(request.ExpectedRevision),
            ForgeConnectionId = request.ForgeConnectionId, Name = request.Name, Owner = request.Owner, IncludeArchived = request.IncludeArchived,
            Enabled = request.Enabled, Repositories = request.Repositories, Include = request.Include, Exclude = request.Exclude,
            IndexAutomatically = request.IndexAutomatically }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSourceMapping.Rule(result.Rule));
    }

    private static async Task<Ok<BrowserDiscoveryRuleEntries>> DiscoveryRuleEntries(Guid ruleId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListDiscoveryRuleEntriesRequest { RuleId = ruleId }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserDiscoveryRuleEntries { Entries = result.Entries.Select(x => new BrowserDiscoveryRuleEntry { Repository = x.Repository,
            Outcome = x.Outcome is { } outcome ? BrowserSearchMapping.As<BrowserDiscoveryEntryOutcome>(outcome) : null,
            RepositoryId = x.RepositoryId is { } id ? BrowserMapping.Revision(id) : null, CheckedAt = x.CheckedAt }).ToArray() });
    }

    private static async Task<Ok<BrowserDiscoveryRuleDeleted>> DeleteDiscoveryRule(Guid ruleId, BrowserDiscoveryRuleDelete request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new DeleteDiscoveryRuleRequest { RuleId = ruleId, ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision) },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserDiscoveryRuleDeleted { RemovedRunCount = result.RemovedRunCount, RemovedLinkCount = result.RemovedLinkCount });
    }

    private static async Task<Ok<BrowserDiscoveryRulePreview>> PreviewDiscoveryRule(BrowserDiscoveryRulePreviewRequest request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new PreviewDiscoveryRuleRequest { ForgeConnectionId = request.ForgeConnectionId, Owner = request.Owner,
            IncludeArchived = request.IncludeArchived, Include = request.Include, Exclude = request.Exclude }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserDiscoveryRulePreview { More = result.More, Repositories = result.Repositories.Select(x => new BrowserDiscoveredRepository {
            Name = x.Name, Archived = x.Archived, Fork = x.Fork, Public = x.Public }).ToArray() });
    }

    private static async Task<Ok<BrowserForgeConnection>> SaveForgeSync(Guid connectionId, BrowserForgeSyncSave request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new SaveForgeConnectionSyncRequest { ForgeConnectionId = connectionId,
            ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision), ChangeCheckMinutes = request.ChangeCheckMinutes,
            DiscoveryMinutes = request.DiscoveryMinutes }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSourceMapping.Connection(result.Connection));
    }

    private static async Task<Ok<BrowserSyncRun>> RequestForgeSync(Guid connectionId, BrowserForgeSyncRequest request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new RequestForgeSyncRequest { ForgeConnectionId = connectionId,
            Kind = BrowserSearchMapping.Input<SourceSyncKind>(request.Kind), RuleId = request.RuleId }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSourceMapping.Run(result.Run));
    }

    private static async Task<Ok<BrowserSyncActivity>> SyncActivity(Guid? connectionId, Guid? ruleId, BrowserSyncKind? kind, string? cursor, int? limit,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListSyncActivityRequest { ForgeConnectionId = connectionId, RuleId = ruleId,
            Kind = kind is { } value ? BrowserSearchMapping.Input<SourceSyncKind>(value) : null, Cursor = cursor, Limit = limit ?? 20 },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserSyncActivity { Runs = result.Runs.Select(BrowserSourceMapping.Run).ToArray(), NextCursor = result.NextCursor });
    }

    private static async Task<Ok<BrowserSyncRun>> SyncRun(Guid runId, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetSyncActivityRequest { RunId = runId }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSourceMapping.Run(result.Run));
    }

    private static async Task<Ok<BrowserRepositoryDirectoryPage>> RepositoryDirectory([FromQuery(Name = "q")] string? query,
        Guid? source, BrowserRepositoryStatus? status, BrowserRepositoryBuildState? build, BrowserRepositoryDirectorySort? sort, bool? gone,
        bool? archived, bool? fork, [FromQuery(Name = "public")] bool? visible, bool? indexing, BrowserRepositoryListAccess? access, string? cursor, int? limit, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var page = await gateway.InvokeAsync(new ListRepositoryDirectoryRequest { Query = query, Source = source,
            Status = status is { } value ? BrowserSearchMapping.Input<RepositoryStatus>(value) : null,
            Build = build is { } state ? BrowserSearchMapping.Input<RepositoryBuildState>(state) : null,
            Sort = sort is { } order ? BrowserSearchMapping.Input<RepositoryDirectorySort>(order) : RepositoryDirectorySort.Name, Gone = gone ?? false,
            Archived = archived, Fork = fork, Public = visible, IndexingEnabled = indexing, Permission = BrowserMapping.Permission(access), Cursor = cursor, Limit = limit ?? 50 },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserRepositoryDirectoryPage { Repositories = page.Repositories.Select(BrowserSourceMapping.DirectoryEntry).ToArray(),
            NextCursor = page.NextCursor, Total = page.Total });
    }

    // A unique match is read like GET /repositories/{id}, which checks access again, so the page needs no second request.
    private static async Task<Ok<BrowserRepositoryLookup>> RepositoryLookup(string name, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var authority = WebApiSecurity.Authority(context);
        var found = await gateway.InvokeAsync(new FindRepositoryRequest { Name = name }, authority, cancellationToken);
        var repository = found.Repository is { } match
            ? BrowserSourceMapping.Repository(await gateway.InvokeAsync(new GetRepositoryRequest { RepositoryId = match.RepositoryId }, authority, cancellationToken))
            : null;
        return TypedResults.Ok(new BrowserRepositoryLookup { Repository = repository, Candidates = found.Candidates.Select(RepositoryName).ToArray() });
    }

    private static BrowserRepositoryName RepositoryName(ResolvedRepository repository) =>
        new() { RepositoryId = BrowserMapping.Revision(repository.RepositoryId), Name = repository.Name };

    private static async Task<Ok<BrowserRepositoryDirectorySummary>> RepositoryDirectorySummary(HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var summary = await gateway.InvokeAsync(new SummarizeRepositoryDirectoryRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserRepositoryDirectorySummary { Total = summary.Total, Statuses = summary.Statuses.Select(x =>
            new BrowserRepositoryStatusCount { Status = BrowserSearchMapping.As<BrowserRepositoryStatus>(x.Status), Repositories = x.Repositories }).ToArray(),
            Builds = summary.Builds.Select(x =>
                new BrowserRepositoryBuildCount { State = BrowserSearchMapping.As<BrowserRepositoryBuildState>(x.State), Repositories = x.Repositories }).ToArray(),
            IndexingOff = summary.IndexingOff, Gone = summary.Gone });
    }

    private static async Task<Ok<BrowserRepository>> Repository(string repositoryId, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetRepositoryRequest { RepositoryId = BrowserMapping.Revision(repositoryId) },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSourceMapping.Repository(result));
    }

    private static async Task<Ok<BrowserRepositoryReadme>> RepositoryReadmeRead(string repositoryId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var authority = WebApiSecurity.Authority(context);
        var id = BrowserMapping.Revision(repositoryId);
        var repository = await gateway.InvokeAsync(new GetRepositoryRequest { RepositoryId = id }, authority, cancellationToken);
        var readme = await RepositoryReadme.ReadAsync(gateway, authority, id, repository.PublishedCommit, cancellationToken);
        return TypedResults.Ok(readme);
    }

    private static async Task<Ok<BrowserIndexConfiguration>> IndexConfiguration(string repositoryId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetIndexConfigurationRequest { RepositoryId = BrowserMapping.Revision(repositoryId) },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSourceMapping.Configuration(result.Configuration));
    }

    private static async Task<Ok<BrowserIndexConfiguration>> UpdateIndexConfiguration(string repositoryId, BrowserIndexConfigurationSave request,
        HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new UpdateIndexConfigurationRequest { RepositoryId = BrowserMapping.Revision(repositoryId),
            ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision), RefSelector = request.RefSelector,
            Settings = BrowserSourceMapping.Settings(request.Settings) }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSourceMapping.Configuration(result.Configuration));
    }

    private static async Task<Ok<BrowserIndexBuild>> RequestIndexBuild(string repositoryId, BrowserIndexBuildRequest request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new RequestIndexBuildRequest { RepositoryId = BrowserMapping.Revision(repositoryId),
            ExpectedConfigurationRevision = BrowserMapping.Revision(request.ExpectedConfigurationRevision), IdempotencyKey = request.IdempotencyKey },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSourceMapping.Build(result.Build));
    }

    private static async Task<Ok<BrowserIndexBuild>> IndexBuild(string repositoryId, Guid buildId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetIndexBuildRequest { RepositoryId = BrowserMapping.Revision(repositoryId), BuildId = buildId },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSourceMapping.Build(result.Build));
    }

    private static async Task<Ok<BrowserIndexBuildPage>> IndexBuilds(string repositoryId, string? cursor, int? limit, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListIndexBuildsRequest { RepositoryId = BrowserMapping.Revision(repositoryId), Cursor = cursor, Limit = limit ?? 20 },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserIndexBuildPage { Builds = result.Builds.Select(BrowserSourceMapping.Build).ToArray(), NextCursor = result.NextCursor });
    }

    private static async Task<Ok<BrowserRepositoryIndexing>> SetRepositoryIndexing(string repositoryId, BrowserRepositoryIndexingSave request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new SetRepositoryIndexingRequest { RepositoryId = BrowserMapping.Revision(repositoryId),
            ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision), Enabled = request.Enabled }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserRepositoryIndexing { IndexingEnabled = result.IndexingEnabled, Revision = BrowserMapping.Revision(result.Revision) });
    }

    private static async Task<Ok<BrowserRepositoryConnections>> RepositoryConnections(string repositoryId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListRepositoryConnectionsRequest { RepositoryId = BrowserMapping.Revision(repositoryId) },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserRepositoryConnections { Connections = result.Connections.Select(BrowserSourceMapping.Connection).ToArray() });
    }

    private static async Task<NoContent> DeleteRepository(string repositoryId, BrowserRepositoryDeletion request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        await gateway.InvokeAsync(new DeleteRepositoryRequest { RepositoryId = BrowserMapping.Revision(repositoryId),
            ExpectedRevision = BrowserMapping.Revision(request.ExpectedRevision) }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.NoContent();
    }
}
