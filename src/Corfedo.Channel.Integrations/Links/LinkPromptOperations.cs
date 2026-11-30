using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Microsoft.EntityFrameworkCore;
using Corfedo.Work;
using IntegrationReplyReason = Corfedo.Data.Entities.Integrations.IntegrationReplyReason;

namespace Corfedo.Channel.Integrations.Links;

/// <summary>The workspace's address slug for a link prompt of an inbound request; null when the request was prompted before. Invoked for the installation's tenant.</summary>
[Operation("integrations.link_prompts.prepare", PlatformRole.Integrations)]
public sealed record PrepareLinkPrompt : ITenantSystemOperation<string?>
{
    public required Guid TenantId { get; init; }
    public required Guid InboundId { get; init; }
}

public sealed class PrepareLinkPromptHandler(CorfedoDbContext db) : IOperationHandler<PrepareLinkPrompt, string?>
{
    public async ValueTask<string?> Handle(PrepareLinkPrompt request, CancellationToken cancellationToken) =>
        await db.IntegrationLinkRequests.AsNoTracking().AnyAsync(x => x.RequestId == request.InboundId, cancellationToken) ? null
            : await db.Tenants.AsNoTracking().Where(x => x.TenantId == request.TenantId).Select(x => x.Slug).SingleAsync(cancellationToken);
}

/// <summary>
/// Records a posted link prompt: the link request with the name Slack shows for the user, the request's reply record and the update scheduled
/// for its expiry. A lock on the inbound ID orders concurrent records; one that finds the request recorded changes nothing and returns false.
/// Invoked for the installation's tenant.
/// </summary>
[Operation("integrations.link_prompts.record", PlatformRole.Integrations)]
public sealed record RecordLinkPrompt : ITenantSystemOperation<bool>
{
    public required Guid TenantId { get; init; }
    public required Guid InboundId { get; init; }
    public required Guid InstallationId { get; init; }
    public required string UserId { get; init; }
    public required string DisplayName { get; init; }
    public required string PromptChannelId { get; init; }
    public required string PromptMessageId { get; init; }
}

public sealed class RecordLinkPromptHandler(CorfedoDbContext db, JobOperations jobs, TimeProvider time) : IOperationHandler<RecordLinkPrompt, bool>
{
    public async ValueTask<bool> Handle(RecordLinkPrompt request, CancellationToken cancellationToken) =>
        await RecordAsync(db, jobs, request, time.GetUtcNow(), beside: null, cancellationToken);

    /// <summary>Records the prompt as <see cref="RecordLinkPrompt"/> describes, with the provider's record of it that <paramref name="beside"/> adds.</summary>
    internal static async Task<bool> RecordAsync(CorfedoDbContext db, JobOperations jobs, RecordLinkPrompt request, DateTimeOffset now,
        Action<CorfedoDbContext>? beside, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({"integration-link-request:" + request.InboundId.ToString("N")}, 0))", cancellationToken);
        if (await db.IntegrationLinkRequests.AnyAsync(x => x.RequestId == request.InboundId, cancellationToken)) return false;
        db.IntegrationLinkRequests.Add(new()
        {
            RequestId = request.InboundId, TenantId = request.TenantId, InstallationId = request.InstallationId, ExternalUserId = request.UserId,
            ExternalDisplayName = request.DisplayName.Length <= 200 ? request.DisplayName : request.DisplayName[..200],
            PromptChannelId = request.PromptChannelId, PromptMessageId = request.PromptMessageId, CreatedAt = now, ExpiresAt = now + IntegrationLinkRequest.Lifetime
        });
        db.IntegrationInboundReplies.Add(new() { InboundId = request.InboundId, TenantId = request.TenantId, Reason = IntegrationReplyReason.LinkPrompt, CreatedAt = now });
        beside?.Invoke(db);
        await db.SaveChangesAsync(cancellationToken);
        await LinkPromptUpdates.RequestAsync(db, jobs, new() { TenantId = request.TenantId, RequestId = request.InboundId }, now + IntegrationLinkRequest.Lifetime,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}

/// <summary>A link prompt to rewrite: its request, its installation and that installation's provider, where it was posted and whether its user is linked now.</summary>
public sealed record LinkPromptState
{
    public required Guid TenantId { get; init; }
    public required Guid RequestId { get; init; }
    public required Guid InstallationId { get; init; }
    public required IntegrationProvider Provider { get; init; }
    public required string PromptChannelId { get; init; }
    public required string PromptMessageId { get; init; }
    public required bool Linked { get; init; }
}

/// <summary>
/// The state of a link request's prompt: linked once the request was used or its user is linked in the installation; null when the request no
/// longer exists. Invoked for the request's tenant.
/// </summary>
[Operation("integrations.link_prompts.state", PlatformRole.Integrations)]
public sealed record GetLinkPromptState : ITenantSystemOperation<LinkPromptState?>
{
    public required Guid TenantId { get; init; }
    public required Guid RequestId { get; init; }
}

public sealed class GetLinkPromptStateHandler(CorfedoDbContext db) : IOperationHandler<GetLinkPromptState, LinkPromptState?>
{
    public async ValueTask<LinkPromptState?> Handle(GetLinkPromptState request, CancellationToken cancellationToken)
    {
        var row = await db.IntegrationLinkRequests.AsNoTracking().SingleOrDefaultAsync(x => x.RequestId == request.RequestId, cancellationToken);
        if (row is null) return null;
        var linked = row.UsedAt is not null || await db.IntegrationAccountLinks.AnyAsync(
            x => x.InstallationId == row.InstallationId && x.ExternalUserId == row.ExternalUserId, cancellationToken);
        var provider = await db.IntegrationInstallations.AsNoTracking().Where(x => x.InstallationId == row.InstallationId).Select(x => x.Provider)
            .SingleAsync(cancellationToken);
        return new()
        {
            TenantId = row.TenantId, RequestId = row.RequestId, InstallationId = row.InstallationId, Provider = provider, PromptChannelId = row.PromptChannelId,
            PromptMessageId = row.PromptMessageId, Linked = linked
        };
    }
}
