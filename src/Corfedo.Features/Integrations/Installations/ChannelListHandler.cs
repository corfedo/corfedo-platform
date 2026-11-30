using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Slack;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Features.Integrations.Teams;
using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Runtime.Security;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Integrations.Installations;

/// <summary>
/// Lists the channels an installation can answer in through its provider, while the installation is active and its app is not disabled. A
/// Slack installation lists them through its bot token: a token Slack rejects or a scope it lacks is reported as a conflict that installing
/// again resolves; the installation is not changed here, since the integrations role records a rejected token when it next acts. A Teams
/// installation lists the standard channels of each team the agent was added to and not removed from, with its app's token, each named
/// "team / channel".
/// </summary>
public sealed class ChannelListHandler(CorfedoDbContext db, SecretStorage secrets, SlackWebApi slack, TeamsCredentials teamsCredentials, TeamsEntra entra,
    Teams.Client.TeamsConnector teams)
    : IOperationHandler<ListIntegrationChannelsRequest, ListIntegrationChannelsResponse>
{
    public async ValueTask<ListIntegrationChannelsResponse> Handle(ListIntegrationChannelsRequest request, CancellationToken cancellationToken)
    {
        var installation = await (from i in db.IntegrationInstallations.AsNoTracking()
                                  join a in db.IntegrationApps.AsNoTracking() on i.AppId equals a.AppId
                                  where i.InstallationId == request.InstallationId
                                  select new { i.Provider, i.State, i.CredentialSecretId, i.AppId, App = a.State }).SingleOrDefaultAsync(cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The integration does not exist.");
        if (installation.State != IntegrationInstallationState.Active || installation.App == IntegrationAppState.Disabled)
            throw new OperationFailure(FailureCode.Conflict, "Channels can be listed only while the integration is active and its app is enabled.");
        return installation.Provider switch
        {
            IntegrationProvider.Slack when installation.CredentialSecretId is { } secret => await SlackChannelsAsync(secret, cancellationToken),
            IntegrationProvider.Slack => throw new OperationFailure(FailureCode.Conflict, "Channels can be listed only while the integration is active and its app is enabled."),
            IntegrationProvider.Teams => await TeamsChannelsAsync(request.InstallationId, installation.AppId, cancellationToken),
            _ => throw new OperationFailure(FailureCode.Conflict, "Channels of this integration cannot be listed.")
        };
    }

    private async Task<ListIntegrationChannelsResponse> TeamsChannelsAsync(Guid installationId, Guid appId, CancellationToken cancellationToken)
    {
        var app = await db.TeamsApps.AsNoTracking().SingleAsync(x => x.AppId == appId, cancellationToken);
        var credential = await teamsCredentials.LoadAsync(app, cancellationToken)
            ?? throw new OperationFailure(FailureCode.Conflict, "The Teams app has no credential, so its channels cannot be listed.");
        var memberships = await db.TeamsConversations.AsNoTracking()
            .Where(x => x.InstallationId == installationId && x.Kind == TeamsMembershipKind.Team && x.RemovedAt == null)
            .OrderBy(x => x.AddedAt).ToListAsync(cancellationToken);
        List<IntegrationWorkspaceChannel> channels = [];
        try
        {
            var token = memberships.Count == 0 ? null : (await entra.AppTokenAsync(credential, credential.HomeTenantId, cancellationToken)).AccessToken;
            foreach (var team in memberships)
            {
                var serviceUrl = new Uri(team.ServiceUrl);
                var name = await teams.TeamNameAsync(token!, serviceUrl, team.ConversationId, cancellationToken) ?? "Team";
                channels.AddRange((await teams.ChannelsAsync(token!, serviceUrl, team.ConversationId, cancellationToken))
                    .Select(x => new IntegrationWorkspaceChannel { Id = x.Id, Name = $"{name} / {x.Name ?? "General"}", Private = false, Member = true }));
            }
        }
        catch (TeamsEntraFailure failure)
        {
            throw new OperationFailure(FailureCode.Conflict, $"Microsoft refused a token for the Teams app ({failure.Code}).");
        }
        catch (TeamsRefusal refusal)
        {
            throw new OperationFailure(FailureCode.Unavailable,
                $"Teams did not list the channels ({refusal.Code ?? ((int)refusal.Status).ToString(System.Globalization.CultureInfo.InvariantCulture)}).");
        }
        var ordered = channels.OrderBy(x => x.Name, StringComparer.Ordinal).ToList();
        return new()
        {
            Channels = [.. ordered.Take(ListIntegrationChannelsRequest.MaximumChannels)], Truncated = ordered.Count > ListIntegrationChannelsRequest.MaximumChannels
        };
    }

    private async Task<ListIntegrationChannelsResponse> SlackChannelsAsync(Guid secret, CancellationToken cancellationToken)
    {
        var token = Encoding.UTF8.GetString(await secrets.ReadTenantAsync(secret, SlackInstallHandlers.BotTokenPurpose, cancellationToken));
        try
        {
            var (channels, truncated) = await slack.ChannelsAsync(token, ListIntegrationChannelsRequest.MaximumChannels, cancellationToken);
            return new()
            {
                Channels = [.. channels.OrderBy(x => x.Name, StringComparer.Ordinal)
                    .Select(x => new IntegrationWorkspaceChannel { Id = x.Id, Name = x.Name, Private = x.Private, Member = x.Member })],
                Truncated = truncated
            };
        }
        catch (SlackCallFailure failure) when (failure.TokenRejected)
        {
            throw new OperationFailure(FailureCode.Conflict, "Slack no longer accepts this connection. Reconnect it, then try again.");
        }
        catch (SlackCallFailure failure) when (failure.ErrorCode == "missing_scope")
        {
            throw new OperationFailure(FailureCode.Conflict, "Reconnect so that Corfedo may list the Slack workspace's channels.");
        }
        catch (SlackCallFailure failure)
        {
            throw new OperationFailure(FailureCode.Unavailable, $"Slack did not list the channels ({failure.ErrorCode}).");
        }
    }
}
