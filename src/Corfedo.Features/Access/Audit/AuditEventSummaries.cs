using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Features.Settings;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Audit;

/// <summary>
/// Shared reading of the workspace's audit events. Categories and the kind select their tenant actions from the registry. Actors are named
/// from the workspace's memberships, removed ones included, so a person shows their current name on every entry.
/// </summary>
internal static class AuditEventSummaries
{
    public static string[] Actions(IReadOnlyList<AuditEventCategory> categories, AuditEventKind? kind) =>
    [
        .. AuditActions.All.Where(x => x.Scope == AuditScope.Tenant
                && (categories.Count == 0 || categories.Contains(Category(x.Category)))
                && (kind is not { } value || x.Kind == Kind(value)))
            .Select(x => x.Name)
    ];

    public static async Task<IReadOnlyList<AuditEventSummary>> DescribeAsync(CorfedoDbContext db, AuditLog audit, Guid tenant, IReadOnlyList<AuditEvent> page,
        CancellationToken cancellationToken)
    {
        Guid[] ids = [.. page.Select(x => x.AuditEventId)];
        var references = (await db.AuditEventReferences.AsNoTracking()
            .Where(x => x.TenantId == tenant && ids.Contains(x.AuditEventId) && x.Role != AuditReferenceRole.Subject)
            .ToListAsync(cancellationToken)).ToLookup(x => x.AuditEventId);
        var system = await audit.SystemActorAsync(db, cancellationToken);
        var people = page.Select(x => x.ActorId)
            .Concat(page.Where(x => x.SubjectKind == AuditObjectKind.Actor).Select(x => Guid.Parse(x.SubjectKey)))
            .Concat(references.SelectMany(x => x).Where(x => x.Kind == AuditObjectKind.Actor).Select(x => Guid.Parse(x.Key)))
            .Where(x => x != system).Distinct().ToArray();
        var names = await db.Memberships.IgnoreQueryFilters([CorfedoQueryFilters.SoftDeletion]).AsNoTracking()
            .Where(x => x.TenantId == tenant && people.Contains(x.ActorId)).ToDictionaryAsync(x => x.ActorId, x => x.DisplayName, cancellationToken);
        var addresses = (await TenantSettingsSource.ReadAsync(db, tenant, cancellationToken)).ShowNetworkAddresses;

        AuditObject Object(AuditObjectKind kind, string key, string? label) => new()
        {
            Type = (AuditObjectType)((int)kind - 1), Key = key,
            Name = kind == AuditObjectKind.Actor ? names.GetValueOrDefault(Guid.Parse(key)) : label
        };
        return [.. page.Select(x => new AuditEventSummary
        {
            AuditEventId = x.AuditEventId, CreatedAt = x.CreatedAt, Action = x.Action, ActorId = x.ActorId, ActorName = names.GetValueOrDefault(x.ActorId),
            ActorIsSystem = x.ActorId == system, Source = (AuditEventSource)((int)x.Source - 1), SourceName = x.SourceName,
            Channel = (InvocationChannel?)x.Channel, RunId = x.RunId, CorrelationId = x.CorrelationId, UserAgent = x.UserAgent, ClientName = x.ClientName,
            ClientVersion = x.ClientVersion,
            NetworkAddress = addresses ? x.NetworkAddress : null, Subject = Object(x.SubjectKind, x.SubjectKey, x.SubjectLabel),
            References = [.. references[x.AuditEventId].OrderBy(y => y.Role).ThenBy(y => y.Kind).ThenBy(y => y.Key, StringComparer.Ordinal)
                .Select(y => new AuditObjectReference { Role = (AuditObjectRole)((int)y.Role - 2), Object = Object(y.Kind, y.Key, y.Label) })],
            Detail = x.Detail
        })];
    }

    // Fleet actions are installation-scoped and never appear in a workspace's log.
    private static AuditEventCategory Category(AuditCategory category) => category switch
    {
        AuditCategory.Access => AuditEventCategory.Access,
        AuditCategory.SignIn => AuditEventCategory.SignIn,
        AuditCategory.Identity => AuditEventCategory.Identity,
        AuditCategory.Sources => AuditEventCategory.Sources,
        AuditCategory.Processing => AuditEventCategory.Processing,
        AuditCategory.Ai => AuditEventCategory.Ai,
        AuditCategory.Security => AuditEventCategory.Security,
        AuditCategory.Integrations => AuditEventCategory.Integrations,
        _ => throw new InvalidOperationException($"The {category} category has no workspace events.")
    };

    private static AuditActionKind Kind(AuditEventKind kind) => kind switch
    {
        AuditEventKind.Change => AuditActionKind.Change,
        AuditEventKind.Activity => AuditActionKind.Activity,
        _ => throw new InvalidOperationException($"The {kind} kind is unknown.")
    };
}
