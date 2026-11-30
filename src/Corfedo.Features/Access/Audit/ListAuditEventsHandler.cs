using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Audit;

/// <summary>
/// A page of the workspace's audit events, newest first with ties broken by descending ID. A read without a cursor is audited after the page
/// is read, so the entry appears from the next read on.
/// </summary>
public sealed class ListAuditEventsHandler(CorfedoDbContext db, OperationAccess access, AuditLog audit, AuditSource source,
    GatewayContinuationTokens tokens, TimeProvider time)
    : IOperationHandler<ListAuditEventsRequest, ListAuditEventsResponse>
{
    public async ValueTask<ListAuditEventsResponse> Handle(ListAuditEventsRequest request, CancellationToken cancellationToken)
    {
        var tenant = access.Tenant.TenantId;
        var now = time.GetUtcNow();
        var intent = Intent(request);
        var events = (request.Cursor is { } cursor ? After(Decode(cursor, intent, now)) : db.AuditEvents).AsNoTracking().Where(x => x.TenantId == tenant);
        if (request.ActorId is { } actor) events = events.Where(x => x.ActorId == actor);
        if (request.Categories.Count > 0 || request.Kind is not null)
        {
            var actions = AuditEventSummaries.Actions(request.Categories, request.Kind);
            events = events.Where(x => actions.Contains(x.Action));
        }
        if (request.From is { } from) events = events.Where(x => x.CreatedAt >= from);
        if (request.To is { } to) events = events.Where(x => x.CreatedAt < to);
        var rows = await events.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.AuditEventId).Take(request.Limit + 1)
            .TagWith("Audit events").ToListAsync(cancellationToken);
        var page = rows.Take(request.Limit).ToList();
        var summaries = await AuditEventSummaries.DescribeAsync(db, audit, tenant, page, cancellationToken);

        if (request.Cursor is null)
        {
            var viewed = AuditActions.AuditViewed.For(AuditRef.Tenant(tenant), new()
            {
                Categories = [.. request.Categories.Select(x => JsonNamingPolicy.SnakeCaseLower.ConvertName(x.ToString()))],
                Kind = request.Kind is { } kind ? JsonNamingPolicy.SnakeCaseLower.ConvertName(kind.ToString()) : null,
                Since = request.From, Until = request.To
            });
            audit.Append(db, source, request.ActorId is { } person ? viewed.With(AuditReferenceRole.Member, AuditRef.Actor(person)) : viewed);
            await db.SaveChangesAsync(cancellationToken);
        }
        return new()
        {
            Events = summaries,
            NextCursor = rows.Count > request.Limit ? Encode(page[^1].CreatedAt, page[^1].AuditEventId, intent, now) : null
        };
    }

    private IQueryable<AuditEvent> After((DateTimeOffset At, Guid Id) after) => db.AuditEvents.FromSqlInterpolated(
        $"SELECT * FROM audit.events WHERE (\"CreatedAt\", \"AuditEventId\") < ({after.At}, {after.Id})");

    // Binds a cursor to the filters it pages; the limit may change between pages.
    private static byte[] Intent(ListAuditEventsRequest request) => SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
        "audit", request.ActorId?.ToString("D") ?? "", string.Join(',', request.Categories.Order()), request.Kind?.ToString() ?? "",
        request.From?.UtcTicks.ToString(CultureInfo.InvariantCulture) ?? "",
        request.To?.UtcTicks.ToString(CultureInfo.InvariantCulture) ?? "")));

    private string Encode(DateTimeOffset at, Guid id, byte[] intent, DateTimeOffset now)
    {
        var position = new byte[24];
        BinaryPrimitives.WriteInt64BigEndian(position, at.UtcTicks);
        id.TryWriteBytes(position.AsSpan(8), bigEndian: true, out _);
        return tokens.Create(new()
        {
            Kind = ReadContinuationKind.AuditEvents, IssuedAt = now, ExpiresAt = now.AddSeconds(GatewayContinuationTokens.LifetimeSeconds),
            IntentHash = intent, Position = position
        });
    }

    private (DateTimeOffset, Guid) Decode(string cursor, byte[] intent, DateTimeOffset now)
    {
        var value = tokens.Validate(cursor, now);
        var at = value.Position.Length == 24 ? BinaryPrimitives.ReadInt64BigEndian(value.Position) : -1;
        if (value.Kind != ReadContinuationKind.AuditEvents || !CryptographicOperations.FixedTimeEquals(value.IntentHash, intent)
            || at < 0 || at > DateTimeOffset.MaxValue.UtcTicks)
            throw new OperationFailure(FailureCode.InvalidArgument, "The cursor does not belong to this listing.");
        return (new DateTimeOffset(at, TimeSpan.Zero), new Guid(value.Position.AsSpan(8), bigEndian: true));
    }
}
