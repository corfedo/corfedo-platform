using Corfedo.Channel.Integrations.Inbound.Processing;
using Corfedo.Channel.Integrations.Runs;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Channel.Integrations.Tests.Fixtures;

/// <summary>
/// A test's processing of a request as an attempt of the integrations process runs it: the request is recorded unless it was, its inbound
/// lease is claimed, the attempt runs with the lease, and the request ends with it (<see cref="EndInboundRequest"/>), so a request that waits
/// for its session keeps its place in the queue and is made due again by the session's handover. An attempt that throws gives the request
/// back, not due, and the error propagates.
/// </summary>
internal static class InboundProcessing
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Processes the request in one attempt; true when it waits for its session.</summary>
    public static async Task<bool> ProcessAsync(this IHost host, RecordedInboundRequest request)
    {
        var leases = host.Services.GetRequiredService<LeaseOperations>();
        var lease = await ClaimAsync(host, request);
        bool waits;
        try { waits = await host.Services.GetRequiredService<IntegrationRuns>().ProcessAsync(request, lease, Ct); }
        catch
        {
            await leases.ReleaseAsync(lease, Due.None, cancellationToken: Ct);
            throw;
        }
        Assert.True(await host.Services.GetRequiredService<OperationInvoker>().InvokeSystemAsync(new EndInboundRequest { Lease = lease, Waits = waits }, Ct));
        return waits;
    }

    /// <summary>Records the request unless it was and claims its inbound lease, as an attempt holds it.</summary>
    public static async Task<Lease<Guid>> ClaimAsync(IHost host, RecordedInboundRequest request)
    {
        var leases = host.Services.GetRequiredService<LeaseOperations>();
        await using var scope = host.Services.CreateAsyncScope();
        await using var db = new CorfedoDbContext(scope.ServiceProvider.GetRequiredService<DbContextOptions<CorfedoDbContext>>(),
            new DatabaseAccessScope { Kind = DatabaseAccessKind.System });
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        if (!await db.IntegrationInboundRecords.AnyAsync(x => x.InboundId == request.InboundId, Ct))
        {
            db.IntegrationInboundRecords.Add(new()
            {
                InboundId = request.InboundId, AppId = request.AppId, Provider = (IntegrationProvider)request.Provider,
                Kind = (IntegrationInboundKind)request.Kind, DeduplicationKey = "test:" + request.InboundId.ToString("N"), TenantId = request.TenantId,
                InstallationId = request.InstallationId, ReceivedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(Ct);
        }
        Assert.True(await leases.ScheduleAsync(db.Database.WorkTransaction(), InboundRequestSource.Source, request.InboundId, Due.Now, cancellationToken: Ct));
        var claimed = Assert.Single(await leases.ClaimAsync(db.Database.WorkTransaction(), InboundRequestSource.Source, [request.InboundId], 1, Ct,
            OwnerId.New()));
        await transaction.CommitAsync(Ct);
        return claimed.Lease;
    }
}
