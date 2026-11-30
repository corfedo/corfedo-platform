using Corfedo.Channel.Integrations.Deliveries;
using Corfedo.Channel.Integrations.Providers;
using Corfedo.Channel.Integrations.Teams.Inbound;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Runtime.Execution;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Corfedo.Channel.Integrations.Teams;

/// <summary>
/// The lifecycle of a Teams installation's conversations. An <c>installationUpdate</c> in a group chat or team records it added
/// (<c>add</c>, and <c>upgrade</c> when a new package version reaches it) or removed (<c>remove</c>); a <c>conversationUpdate</c> that
/// removes the agent from a group chat, and a refusal that says the agent is no longer in a conversation or was blocked there, record it
/// removed too. Removal withdraws the open deliveries of the chat or of the team's channels, so nothing more is sent there. Personal
/// chats are not recorded: <c>installationUpdate</c> comes per user, and Teams refuses posts to a user who removed the app.
/// </summary>
public sealed class TeamsLifecycle(OperationInvoker destination, ILogger<TeamsLifecycle> logger)
{
    public async Task HandleAsync(IntegrationInstallation installation, TeamsActivity activity, CancellationToken cancellationToken)
    {
        if (activity.Private || Membership(activity) is not { } membership) return;
        switch (activity.Type)
        {
            case "installationUpdate" when activity.Action is "add" or "upgrade" or "add-upgrade":
                await RecordAsync(installation, membership, activity.ServiceUrl, removed: false, cancellationToken);
                break;
            case "installationUpdate" when activity.Action is "remove":
                await RecordAsync(installation, membership, activity.ServiceUrl, removed: true, cancellationToken);
                break;
            case "conversationUpdate" when membership.Kind == TeamsMembershipKind.GroupChat
                && activity.MembersRemoved.Contains(installation.BotUserId, StringComparer.OrdinalIgnoreCase):
                await RecordAsync(installation, membership, activity.ServiceUrl, removed: true, cancellationToken);
                break;
        }
    }

    /// <summary>Records the agent removed from the conversation of a request whose post Teams refused because the agent is no longer there.</summary>
    public async Task RemovedAsync(IntegrationInstallation installation, TeamsActivity activity, CancellationToken cancellationToken)
    {
        if (!activity.Private && Membership(activity) is { } membership)
            await RecordAsync(installation, membership, activity.ServiceUrl, removed: true, cancellationToken);
    }

    /// <summary>The group chat, or the team of a channel, that an activity's conversation belongs to.</summary>
    public static (string Id, TeamsMembershipKind Kind)? Membership(TeamsActivity activity) => activity.Kind switch
    {
        TeamsConversationKind.GroupChat => (activity.ConversationId, TeamsMembershipKind.GroupChat),
        TeamsConversationKind.Channel when activity.TeamId is { } team => (team, TeamsMembershipKind.Team),
        _ => null
    };

    private async Task RecordAsync(IntegrationInstallation installation, (string Id, TeamsMembershipKind Kind) membership, Uri serviceUrl, bool removed,
        CancellationToken cancellationToken)
    {
        var withdrawn = await destination.InvokeSystemAsync(new RecordTeamsConversation
        {
            TenantId = installation.TenantId, InstallationId = installation.InstallationId, ConversationId = membership.Id, Kind = membership.Kind,
            ServiceUrl = serviceUrl.AbsoluteUri, Removed = removed
        }, cancellationToken);
        if (removed)
            logger.LogInformation("Teams installation {InstallationId} was removed from a {Kind}; {Withdrawn} open deliveries were withdrawn.",
                installation.InstallationId, membership.Kind, withdrawn);
    }
}

/// <summary>
/// Records the agent added to, or removed from, a group chat or team. An add keeps the conversation's latest <c>serviceUrl</c> and clears an
/// earlier removal; a removal of a recorded or unrecorded conversation records it removed and, in the same transaction, withdraws the open
/// deliveries in the chat or in the team's channels. Invoked for the installation's tenant; returns the deliveries withdrawn.
/// </summary>
[Operation("integrations.teams_conversations.record", PlatformRole.Integrations)]
public sealed record RecordTeamsConversation : ITenantSystemOperation<int>
{
    public required Guid TenantId { get; init; }
    public required Guid InstallationId { get; init; }
    public required string ConversationId { get; init; }
    public required TeamsMembershipKind Kind { get; init; }
    public required string ServiceUrl { get; init; }
    public required bool Removed { get; init; }
}

public sealed class RecordTeamsConversationHandler(CorfedoDbContext db, DeliveryLeases leases, IEnumerable<IIntegrationProvider> providers, TimeProvider time)
    : IOperationHandler<RecordTeamsConversation, int>
{
    public async ValueTask<int> Handle(RecordTeamsConversation request, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        DateTimeOffset? removedAt = request.Removed ? now : null;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO channels.teams_conversations AS c ("InstallationId", "ConversationId", "TenantId", "Kind", "ServiceUrl", "AddedAt", "RemovedAt")
            VALUES ({request.InstallationId}, {request.ConversationId}, {request.TenantId}, {(int)request.Kind}, {request.ServiceUrl}, {now}, {removedAt})
            ON CONFLICT ("InstallationId", "ConversationId") DO UPDATE SET "ServiceUrl" = EXCLUDED."ServiceUrl",
                "AddedAt" = CASE WHEN EXCLUDED."RemovedAt" IS NULL AND c."RemovedAt" IS NOT NULL THEN EXCLUDED."AddedAt" ELSE c."AddedAt" END,
                "RemovedAt" = CASE WHEN EXCLUDED."RemovedAt" IS NULL THEN NULL ELSE COALESCE(c."RemovedAt", EXCLUDED."RemovedAt") END
            """, cancellationToken);
        if (!request.Removed)
        {
            await transaction.CommitAsync(cancellationToken);
            return 0;
        }
        // Not composed: a data-modifying statement cannot be a subquery.
        var withdrawn = await db.Database.SqlQuery<Guid>($"""
            UPDATE channels.integration_deliveries d SET "WithdrawnAt" = {now}, "Revision" = d."Revision" + 1, "UpdatedAt" = {now}
            FROM channels.teams_deliveries t
            WHERE t."RunId" = d."RunId" AND d."TenantId" = {request.TenantId} AND d."InstallationId" = {request.InstallationId}
                AND d."State" = {(int)IntegrationDeliveryState.Open} AND d."WithdrawnAt" IS NULL
                AND (t."TeamId" = {request.ConversationId} OR t."TeamId" IS NULL AND d."ExternalChannelId" = {request.ConversationId})
            RETURNING d."RunId" AS "Value"
            """).ToListAsync(cancellationToken);
        if (withdrawn.Count > 0)
            foreach (var provider in providers) await provider.ClearWithdrawnAsync(db, withdrawn, cancellationToken);
        await leases.WithdrawAsync(db, withdrawn, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return withdrawn.Count;
    }
}
