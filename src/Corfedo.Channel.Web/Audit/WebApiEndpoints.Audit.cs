using System.Text.Json;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Indexing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Web;

public static partial class WebApiEndpoints
{
    // The audit log, the network address and credential masking settings and the progress of rebuilds after a workspace input changes.
    // Setting changes pass the Web API antiforgery check.
    private static void MapAudit(RouteGroupBuilder secured)
    {
        secured.MapGet("/audit", AuditEvents).WithName("browserAuditEvents");
        secured.MapGet("/audit/recent-changes", RecentAuditChanges).WithName("browserRecentAuditChanges");
        secured.MapPost("/settings/network-addresses", ChangeNetworkAddresses).WithName("browserChangeNetworkAddresses");
        secured.MapPost("/settings/credential-masking", ChangeCredentialMasking).WithName("browserChangeCredentialMasking");
        secured.MapGet("/settings/build-inputs/progress", BuildInputProgress).WithName("browserBuildInputProgress");
    }

    private static async Task<Ok<BrowserAuditPage>> AuditEvents(Guid? actor, [FromQuery(Name = "category")] BrowserAuditCategory[]? categories,
        BrowserAuditKind? kind, DateTimeOffset? from, DateTimeOffset? to, string? cursor, int? limit, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var page = await gateway.InvokeAsync(new ListAuditEventsRequest
        {
            ActorId = actor, Categories = [.. (categories ?? []).Select(x => BrowserSearchMapping.Input<AuditEventCategory>(x))],
            Kind = kind is { } value ? BrowserSearchMapping.Input<AuditEventKind>(value) : null, From = from, To = to,
            Cursor = cursor, Limit = limit ?? 50
        }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserAuditPage { Events = [.. page.Events.Select(AuditEvent)], NextCursor = page.NextCursor });
    }

    private static async Task<Ok<BrowserRecentAuditChanges>> RecentAuditChanges(int? limit, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListRecentAuditChangesRequest { Limit = limit ?? 5 }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserRecentAuditChanges { Events = [.. result.Events.Select(AuditEvent)] });
    }

    private static BrowserAuditEvent AuditEvent(AuditEventSummary x) => new()
    {
        AuditEventId = x.AuditEventId, CreatedAt = x.CreatedAt, Action = x.Action, ActorId = x.ActorId, ActorName = x.ActorName, ActorIsSystem = x.ActorIsSystem,
        Source = BrowserSearchMapping.As<BrowserAuditSource>(x.Source), SourceName = x.SourceName,
        Channel = x.Channel is { } channel ? BrowserSearchMapping.As<BrowserAuditChannel>(channel) : null, RunId = x.RunId, CorrelationId = x.CorrelationId,
        UserAgent = x.UserAgent, ClientName = x.ClientName, ClientVersion = x.ClientVersion, NetworkAddress = x.NetworkAddress, Subject = AuditObject(x.Subject),
        References = [.. x.References.Select(y => new BrowserAuditReference { Role = BrowserSearchMapping.As<BrowserAuditObjectRole>(y.Role), Object = AuditObject(y.Object) })],
        Detail = x.Detail is { } detail ? JsonElement.Parse(detail) : null
    };

    private static BrowserAuditObject AuditObject(AuditObject x) => new() { Type = BrowserSearchMapping.As<BrowserAuditObjectType>(x.Type), Key = x.Key, Name = x.Name };

    private static async Task<Ok<BrowserNetworkAddressesChange>> ChangeNetworkAddresses(BrowserNetworkAddressesChange request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ChangeNetworkAddressesRequest { Show = request.Show }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserNetworkAddressesChange { Show = result.Show });
    }

    private static async Task<Ok<BrowserCredentialMaskingChange>> ChangeCredentialMasking(BrowserCredentialMaskingChange request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ChangeCredentialMaskingRequest { Enabled = request.Enabled }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserCredentialMaskingChange { Enabled = result.Enabled });
    }

    private static async Task<Ok<BrowserBuildInputProgress>> BuildInputProgress(HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new GetBuildInputProgressRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserBuildInputProgress { Current = result.Current, Paused = result.Paused, Failed = result.Failed,
            Pending = result.Pending, Total = result.Total });
    }
}
