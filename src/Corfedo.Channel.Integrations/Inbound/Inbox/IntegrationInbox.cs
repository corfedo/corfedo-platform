using Corfedo.Contracts.Integrations;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using InboundKind = Corfedo.Data.Entities.Integrations.IntegrationInboundKind;
using InstallationState = Corfedo.Data.Entities.Integrations.IntegrationInstallationState;

namespace Corfedo.Channel.Integrations.Inbound.Inbox;

/// <summary>
/// Records inbound requests once per (app, kind, deduplication key). A new request commits its record with its body, due for processing on the
/// inbound lease source (<see cref="IntegrationInboundLeases"/>), and the source's due signal in one transaction, so ingress acknowledges the
/// provider only after the request is stored; a redelivered request records nothing and wakes nothing. The insert is not seen by Corfedo Work's
/// EF wake-up, so the signal is sent here. The record carries the app's installation in the request's workspace, unless it was uninstalled or
/// belongs to another tenant than the app's, and that installation's tenant for an app without one. Ingress calls this through its recording
/// operations (<see cref="RecordInboundRequest"/> in the webhooks role and Socket Mode's in the integrations role). An <c>admit</c> check runs in
/// the record's transaction before the insert, so what it checks, and the locks it takes, hold until the record commits; it throws to refuse.
/// </summary>
public static class IntegrationInbox
{
    /// <summary>Whether the request was new; false for a redelivery of a recorded request.</summary>
    public static async Task<bool> RecordAsync(CorfedoDbContext db, IWorkSignals signals, InboundRequest request, DateTimeOffset now,
        CancellationToken cancellationToken, Func<CorfedoDbContext, CancellationToken, Task>? admit = null)
    {
        if (request.DeduplicationKey.Length is 0 or > InboundRequest.MaximumDeduplicationKeyLength)
            throw new ArgumentException($"A deduplication key has 1–{InboundRequest.MaximumDeduplicationKeyLength} characters.", nameof(request));
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (admit is not null) await admit(db, cancellationToken);
        var recorded = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO channels.integration_inbound_records ("InboundId", "AppId", "Provider", "Kind", "DeduplicationKey", "TenantId", "InstallationId",
                "Question", "ReceivedAt", "Payload", "DueAt")
            SELECT {Guid.NewGuid()}, {request.AppId}, {(int)request.Provider}, {(int)(InboundKind)request.Kind}, {request.DeduplicationKey}, COALESCE({request.TenantId}::uuid, i."TenantId"),
                i."InstallationId", {(int?)request.Question}::integer, {now}, {request.Payload}, {now}
            FROM (SELECT 1) AS request LEFT JOIN channels.integration_installations i ON i."AppId" = {request.AppId}
                AND i."ExternalWorkspaceId" = {request.ExternalWorkspaceId}::text AND i."State" <> {(int)InstallationState.Uninstalled}
                AND ({request.TenantId}::uuid IS NULL OR i."TenantId" = {request.TenantId}::uuid)
            ON CONFLICT ("AppId", "Kind", "DeduplicationKey") DO NOTHING
            """, cancellationToken);
        if (recorded == 0) return false;
        await signals.SendAsync(db.Database.WorkTransaction(), WorkTopics.Due, IntegrationInboundLeases.Name, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
