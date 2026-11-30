using Corfedo.Channel.Integrations.Deliveries;
using Corfedo.Channel.Integrations.Links;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Conversations;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Integrations.Teams.Inbound;

/// <summary>
/// Records the delivery of a run a Teams request started: binds the conversation to the run's conversation and opens the delivery, due for the
/// relay, with the requester and their name, the ID of their message, the conversation's <c>serviceUrl</c> and kind, and a channel's team. The
/// conversation is keyed as its request is (<see cref="TeamsActivity.Key"/>): a personal chat thread by its chat and root, any other by its
/// conversation ID without a thread, as a channel thread's conversation ID names its root message. A redelivered request finds its delivery
/// recorded and changes nothing else. Invoked for the installation's tenant.
/// </summary>
[Operation("integrations.teams_deliveries.open", PlatformRole.Integrations)]
public sealed record OpenTeamsDelivery : ITenantSystemOperation<Unit>
{
    public required Guid TenantId { get; init; }
    public required Guid InstallationId { get; init; }
    public required long AccessRevision { get; init; }
    public required Guid InboundId { get; init; }
    public required Guid ActorId { get; init; }
    public required Guid RunId { get; init; }
    public required Guid ConversationId { get; init; }
    public required long AfterSequence { get; init; }
    public required string ChannelId { get; init; }
    public required string ThreadId { get; init; }
    public required string RecipientUserId { get; init; }
    public required string RecipientName { get; init; }
    public required string RequestActivityId { get; init; }
    public required string ServiceUrl { get; init; }
    public required TeamsConversationKind Kind { get; init; }
    public string? TeamId { get; init; }
}

public sealed class OpenTeamsDeliveryHandler(CorfedoDbContext db, DeliveryLeases leases, TimeProvider time) : IOperationHandler<OpenTeamsDelivery, Unit>
{
    public async ValueTask<Unit> Handle(OpenTeamsDelivery request, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var tenantId = request.TenantId;
        var name = request.RecipientName.Length <= TeamsDelivery.MaximumRecipientNameLength
            ? request.RecipientName : request.RecipientName[..TeamsDelivery.MaximumRecipientNameLength];
        // An ID longer than Teams' message IDs is not recorded, and the answer replies to no message.
        var requestActivityId = request.RequestActivityId.Length <= TeamsDelivery.MaximumActivityIdLength ? request.RequestActivityId : null;
        var thread = new ExternalThread { InstallationId = request.InstallationId, ChannelId = request.ChannelId, ThreadId = request.ThreadId, ActorId = request.ActorId };
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await ConversationBindings.BindAsync(db, tenantId, thread, request.ConversationId, request.AccessRevision, now, cancellationToken);
        // Not composed: a data-modifying WITH must stay at the top level.
        var opened = await db.Database.SqlQuery<Guid>($"""
            WITH delivery AS (
                INSERT INTO channels.integration_deliveries ("RunId", "TenantId", "InstallationId", "InboundId", "ActorId", "ConversationId",
                    "ExternalChannelId", "ExternalThreadId", "Cursor", "State", "Revision", "CreatedAt", "UpdatedAt")
                VALUES ({request.RunId}, {tenantId}, {request.InstallationId}, {request.InboundId}, {request.ActorId}, {request.ConversationId},
                    {request.ChannelId}, {request.ThreadId}, {request.AfterSequence}, {(int)IntegrationDeliveryState.Open}, 1, {now}, {now})
                ON CONFLICT ("RunId") DO NOTHING
                RETURNING "RunId")
            INSERT INTO channels.teams_deliveries ("RunId", "TenantId", "RecipientUserId", "RecipientName", "RequestActivityId", "ServiceUrl", "Kind", "TeamId",
                "State", "StreamSequence", "AnswerMessages")
            SELECT "RunId", {tenantId}, {request.RecipientUserId}, {name}, {requestActivityId}, {request.ServiceUrl}, {(int)request.Kind}, {request.TeamId},
                {(int)TeamsDeliveryState.Pending}, 0, 0 FROM delivery
            RETURNING "RunId" AS "Value"
            """).ToListAsync(cancellationToken);
        if (opened.Count == 1) await leases.ScheduleAsync(db, request.RunId, Due.Now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return default;
    }
}

/// <summary>
/// Records a posted Teams link prompt as <see cref="RecordLinkPrompt"/> does, with the requester's Teams user ID, the <c>serviceUrl</c> of its
/// conversation and whether it is a targeted message. Invoked for the installation's tenant.
/// </summary>
[Operation("integrations.teams_link_prompts.record", PlatformRole.Integrations)]
public sealed record RecordTeamsLinkPrompt : ITenantSystemOperation<bool>
{
    public Guid TenantId => Prompt.TenantId;
    public required RecordLinkPrompt Prompt { get; init; }
    public required string TeamsUserId { get; init; }
    public required string ServiceUrl { get; init; }
    public required bool Targeted { get; init; }
}

/// <summary>How the app reaches a user in a 1:1 chat: their Teams user ID, the <c>serviceUrl</c> and the installation's Entra tenant.</summary>
public sealed record TeamsUserChat
{
    public required string UserId { get; init; }
    public required Uri ServiceUrl { get; init; }
    public required Guid EntraTenantId { get; init; }
}

/// <summary>
/// How the app reaches a Teams user of the installation in a 1:1 chat (<see cref="TeamsUserAddress"/>); null when none was recorded. Invoked for
/// the installation's tenant.
/// </summary>
[Operation("integrations.teams_user_addresses.get", PlatformRole.Integrations)]
public sealed record GetTeamsUserAddress : ITenantSystemOperation<TeamsUserChat?>
{
    public required Guid TenantId { get; init; }
    public required Guid InstallationId { get; init; }
    public required string ExternalUserId { get; init; }
}

/// <summary>A Teams link prompt's record; null when the request no longer exists. Invoked for the request's tenant.</summary>
[Operation("integrations.teams_link_prompts.get", PlatformRole.Integrations)]
public sealed record GetTeamsLinkPrompt : ITenantSystemOperation<TeamsLinkPrompt?>
{
    public required Guid TenantId { get; init; }
    public required Guid RequestId { get; init; }
}

/// <summary>
/// Whether the agent was removed from a group chat or from a channel's team (<see cref="TeamsConversation"/>), so nothing more is sent there.
/// Invoked for the installation's tenant.
/// </summary>
[Operation("integrations.teams_conversations.removed", PlatformRole.Integrations)]
public sealed record TeamsConversationRemoved : ITenantSystemOperation<bool>
{
    public required Guid TenantId { get; init; }
    public required Guid InstallationId { get; init; }
    public required string ConversationId { get; init; }
}

/// <summary>
/// Whether the installation answers personal chats in threads (<see cref="TeamsInstallation.PersonalChatThreads"/>), as it does unless an
/// administrator turned it off. Invoked for the installation's tenant.
/// </summary>
[Operation("integrations.teams_installations.personal_chat_threads", PlatformRole.Integrations)]
public sealed record TeamsPersonalChatThreads : ITenantSystemOperation<bool>
{
    public required Guid TenantId { get; init; }
    public required Guid InstallationId { get; init; }
}

public sealed class TeamsInboundHandlers(CorfedoDbContext db, JobOperations jobs, TimeProvider time)
    : IOperationHandler<RecordTeamsLinkPrompt, bool>, IOperationHandler<GetTeamsLinkPrompt, TeamsLinkPrompt?>, IOperationHandler<TeamsConversationRemoved, bool>,
        IOperationHandler<TeamsPersonalChatThreads, bool>, IOperationHandler<GetTeamsUserAddress, TeamsUserChat?>
{
    public async ValueTask<bool> Handle(RecordTeamsLinkPrompt request, CancellationToken cancellationToken) =>
        await RecordLinkPromptHandler.RecordAsync(db, jobs, request.Prompt, time.GetUtcNow(), beside: context => context.TeamsLinkPrompts.Add(new()
        {
            RequestId = request.Prompt.InboundId, TenantId = request.TenantId, UserId = request.TeamsUserId, ServiceUrl = request.ServiceUrl,
            Targeted = request.Targeted
        }), cancellationToken);

    public async ValueTask<TeamsUserChat?> Handle(GetTeamsUserAddress request, CancellationToken cancellationToken)
    {
        var found = await (from address in db.TeamsUserAddresses.AsNoTracking()
                           join installation in db.IntegrationInstallations.AsNoTracking() on address.InstallationId equals installation.InstallationId
                           where address.InstallationId == request.InstallationId && address.ExternalUserId == request.ExternalUserId
                           select new { address.UserId, address.ServiceUrl, installation.ExternalWorkspaceId }).SingleOrDefaultAsync(cancellationToken);
        return found is null ? null : new() { UserId = found.UserId, ServiceUrl = new Uri(found.ServiceUrl), EntraTenantId = Guid.Parse(found.ExternalWorkspaceId) };
    }

    public async ValueTask<TeamsLinkPrompt?> Handle(GetTeamsLinkPrompt request, CancellationToken cancellationToken) =>
        await db.TeamsLinkPrompts.AsNoTracking().SingleOrDefaultAsync(x => x.RequestId == request.RequestId, cancellationToken);

    public async ValueTask<bool> Handle(TeamsConversationRemoved request, CancellationToken cancellationToken) =>
        await db.TeamsConversations.AsNoTracking().AnyAsync(x => x.InstallationId == request.InstallationId
            && x.ConversationId == request.ConversationId && x.RemovedAt != null, cancellationToken);

    public async ValueTask<bool> Handle(TeamsPersonalChatThreads request, CancellationToken cancellationToken) =>
        !await db.TeamsInstallations.AsNoTracking().AnyAsync(x => x.InstallationId == request.InstallationId && !x.PersonalChatThreads, cancellationToken);
}
