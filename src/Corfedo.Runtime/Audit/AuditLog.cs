using System.Text;
using System.Text.Json;
using Corfedo.Data.Configuration.Audit;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Runtime.Audit;

/// <summary>
/// The single audit writer. It adds the event and its references to the context that makes the change and never saves, begins or commits: the
/// caller's transaction makes the change and its audit atomic. The event's change set is stamped when the context saves.
/// </summary>
public sealed class AuditLog(TimeProvider time)
{
    private Guid? _systemActor;

    /// <summary>The installation's system actor, which automated transitions are attributed to. It never changes once the installation exists.</summary>
    public async Task<Guid> SystemActorAsync(CorfedoDbContext db, CancellationToken cancellationToken)
    {
        if (_systemActor is { } known) return known;
        var actors = await db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking()
            .Where(x => x.Kind == ActorKind.System && x.State == ActorState.Active).Select(x => x.ActorId).Take(2).ToListAsync(cancellationToken);
        return actors.Count == 1 ? (_systemActor = actors[0]).Value : throw new InvalidOperationException("Audit requires exactly one active system actor.");
    }

    public void Append(CorfedoDbContext db, AuditSource source, AuditEntry entry)
    {
        var action = entry.Action;
        if (!AuditActions.IsRegistered(action))
            throw new InvalidOperationException($"Unregistered audit action {action.Name}.");
        if (entry.Subject.Kind != action.SubjectKind)
            throw new InvalidOperationException($"{action.Name} audits a {action.SubjectKind}.");
        if (action.DetailType is null ? entry.Detail is not null : entry.Detail?.GetType() != action.DetailType)
            throw new InvalidOperationException($"{action.Name} records {action.DetailType?.Name ?? "no detail"}.");
        if (source.ActorId == Guid.Empty)
            throw new InvalidOperationException("Audit requires the acting principal.");
        var tenant = action.Scope == AuditScope.Tenant
            ? source.TenantId ?? throw new InvalidOperationException($"{action.Name} is tenant-scoped and needs the source's tenant.")
            : (Guid?)null;
        var detail = entry.Detail is null ? null : JsonSerializer.Serialize(entry.Detail, action.DetailType!, AuditDetailJson.Default);
        if (detail is not null && Encoding.UTF8.GetByteCount(detail) > AuditConfiguration.MaximumDetailBytes)
            throw new InvalidOperationException($"{action.Name} detail exceeds {AuditConfiguration.MaximumDetailBytes} bytes.");
        var at = entry.At ?? time.GetUtcNow();
        var row = new AuditEvent
        {
            AuditEventId = Guid.CreateVersion7(at),
            CreatedAt = at,
            TenantId = tenant,
            Action = action.Name,
            ActorId = source.ActorId,
            Source = source.Kind,
            SourceName = source.SourceName,
            Channel = source.Channel,
            Origin = source.Origin,
            CredentialKind = source.CredentialKind,
            CredentialReference = source.CredentialReference,
            RunId = source.RunId,
            ToolInvocationId = source.ToolInvocationId,
            CorrelationId = source.CorrelationId,
            UserAgent = source.UserAgent,
            ClientName = source.ClientName,
            ClientVersion = source.ClientVersion,
            NetworkAddress = source.NetworkAddress,
            SubjectKind = entry.Subject.Kind,
            SubjectKey = entry.Subject.Key,
            SubjectLabel = entry.Subject.Label,
            Detail = detail
        };
        db.AuditEvents.Add(row);
        db.AuditEventReferences.AddRange(References(row, entry));
    }

    // The subject is a reference with role Subject; duplicates of (role, kind, key) are dropped.
    private static IEnumerable<AuditEventReference> References(AuditEvent row, AuditEntry entry) =>
        entry.References.Prepend((Role: AuditReferenceRole.Subject, Object: entry.Subject)).DistinctBy(x => (x.Role, x.Object.Kind, x.Object.Key))
            .Select(x => new AuditEventReference
            {
                AuditEventId = row.AuditEventId,
                TenantId = row.TenantId,
                CreatedAt = row.CreatedAt,
                Role = x.Role,
                Kind = x.Object.Kind,
                Key = x.Object.Key,
                Label = x.Object.Label
            });
}
