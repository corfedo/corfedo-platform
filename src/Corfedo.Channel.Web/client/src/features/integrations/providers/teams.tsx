import { useMutation, useQuery } from '@tanstack/react-query';
import { browserChangeTeamsIntegration, browserRemoveTeamsApp, type BrowserIntegration } from '../../../api/generated';
import { responseData } from '../../../api/http';
import { useSecurityScope } from '../../../app/context';
import type { SecurityScope } from '../../../app/security';
import { useWriteAction } from '../../../app/writeAction';
import { Failure, Loading } from '../../../components/Primitives';
import { SettingRow, SwitchSetting } from '../../../components/corfedo/SettingRows';
import { tokenFailure } from '../integrations';
import { integrationKeys, refreshIntegrations, teamsInstallationQuery } from '../queries';
import { providerNames } from './names';
import type { FailureText, InstallationParts, IntegrationProviderUi } from './provider';

// Teams' refusals that an administrator can act on; any other code is shown as Teams reported it.
const refusals: Record<string, string> = {
  BotNotInConversationRoster: 'The app is no longer in the conversation.',
  BotDisabledByAdmin: 'A Teams administrator blocked the app.',
  ConversationBlockedByUser: 'The person who asked blocked the app.',
};

// A reply also fails when Corfedo holds no credentials for the app or Microsoft Entra refuses them (AADSTS codes).
export function teamsRefusal(code: string): FailureText {
  if (code === 'app_credential_missing') return { text: 'Corfedo has no credentials for the Teams app.' };
  if (code.startsWith('AADSTS')) return tokenFailure(code);
  return refusals[code] ? { text: refusals[code] } : { text: 'Teams refused the reply:', code };
}

/**
 * An own app's setup as plain text for a Microsoft administrator, for someone who cannot open Microsoft's admin pages: what to do there with
 * the app's redirect URLs and messaging endpoint, what to send back, and what they receive afterwards. It follows the steps of the app page.
 */
export function teamsSetupText(app: { name: string; redirectUrls: readonly string[]; messagingEndpoint: string }): string {
  return [
    `Corfedo setup for Microsoft Teams: ${app.name}`,
    [
      '1. Create the bot. In Azure, in your Microsoft organization’s directory, create an Azure Bot of type Single Tenant with a new app ID, set ' +
        'this messaging endpoint and add the Microsoft Teams channel. Without an Azure subscription, create the bot in the Teams Developer Portal ' +
        'instead and choose HTTPS endpoint for this messaging endpoint:',
      app.messagingEndpoint,
    ].join('\n'),
    [
      '2. In the Microsoft Entra admin center, open the app the bot registered. Add these Web redirect URLs:',
      ...app.redirectUrls,
      'Then upload a certificate or add a client secret.',
    ].join('\n'),
    '3. Send back the Application (client) ID, the Directory (tenant) ID, and the certificate with its private key or the client secret.',
    '4. Upload the app package you will receive to your organization’s app catalog: in the Teams app store under Manage your apps, or in the ' +
      'Teams admin center under Manage apps. People find the app in Teams only after this.',
    '5. You will receive a link to approve Corfedo for the organization.',
  ].join('\n\n');
}

export const personalChatThreads = {
  name: 'Answer in threads in personal chats',
  value: 'Each question and its follow-ups stay together in their own thread.',
};

/** Saves whether personal chats are answered in threads, at the integration's revision the page shows. */
export function changeTeamsIntegration(scope: SecurityScope, entry: BrowserIntegration, personalChatThreads: boolean) {
  return scope.run((signal) =>
    responseData(
      browserChangeTeamsIntegration({
        client: scope.client,
        signal,
        headers: scope.headers,
        path: { installationId: entry.summary.installationId },
        body: { expectedRevision: entry.summary.revision, personalChatThreads },
      }),
    ),
  );
}

/**
 * Whether personal chats are answered in a thread under each message. The switch shows the saved setting and moves once a change is
 * saved, which also stores the integration at its new revision.
 */
function useTeamsInstallation(entry: BrowserIntegration, writable: boolean): InstallationParts {
  const scope = useSecurityScope();
  const write = useWriteAction('IntegrationsWrite');
  const { installationId } = entry.summary;
  const settings = useQuery(teamsInstallationQuery(scope, installationId));
  const save = useMutation({
    mutationFn: (personalChatThreads: boolean) => changeTeamsIntegration(scope, entry, personalChatThreads),
    onSuccess: (saved) => {
      scope.queries.setQueryData(integrationKeys.installation(scope, installationId), saved.integration);
      scope.queries.setQueryData(integrationKeys.teamsInstallation(scope, installationId), saved.teams);
      refreshIntegrations(scope);
    },
  });
  const answers = settings.isError ? (
    <SettingRow
      name={personalChatThreads.name}
      value={<Failure className="my-0" error={settings.error} retry={() => void settings.refetch()} />}
    />
  ) : !settings.data ? (
    <SettingRow name={personalChatThreads.name} value={<Loading>Loading…</Loading>} />
  ) : (
    <SwitchSetting
      name={personalChatThreads.name}
      value={personalChatThreads.value}
      checked={settings.data.personalChatThreads}
      disabled={save.isPending}
      onRequest={writable ? (next) => save.mutate(next) : undefined}
      write={write}
    >
      {save.isError && <Failure className="my-0" error={save.error} title="The setting was not saved" />}
    </SwitchSetting>
  );
  return { answers };
}

/** A Teams integration holds no token or permissions of its own, so it has nothing to reconnect and no state of its own to show. */
export const teams: IntegrationProviderUi = {
  name: providerNames.Teams,
  line: 'People ask Corfedo in Teams and Microsoft 365 Copilot and get answers with their own access.',
  chat: 'Teams',
  signIn: 'Microsoft',
  workspace: 'Microsoft organization',
  workspaceId: 'Tenant ID',
  peopleWorkspace: 'organization',
  account: 'Teams account',
  app: 'Teams app',
  ownApp: 'Your Teams app',
  setUp: 'Set up Microsoft Teams',
  addTo: 'Add to Microsoft Teams',
  addToAnother: 'Add to another Microsoft organization',
  notAdded: 'Not added to a Microsoft organization yet.',
  // Only the organization that registered the workspace's own app can approve it, so that app serves one integration. An app provided by
  // Corfedo is approved in any organization.
  canAdd: (app, inUse) => app.kind === 'Deployment' || !inUse,
  addedOnce: 'An app you register connects one Microsoft organization.',
  routes: {
    newApp: '/settings/integrations/teams/apps/new',
    app: '/settings/integrations/teams/apps/$appId',
    add: '/settings/integrations/teams/apps/$appId/install',
  },
  removeApp: (scope, app) =>
    scope.run((signal) =>
      responseData(
        browserRemoveTeamsApp({
          client: scope.client,
          signal,
          headers: scope.headers,
          path: { appId: app.appId },
          body: { expectedRevision: app.revision },
        }),
      ),
    ),
  appRemoved:
    'Its credentials are deleted from Corfedo, and its waiting approval requests are cancelled. Delete the app in Microsoft Entra too if you no longer need it.',
  // Channels are listed as "team / channel".
  channelName: (name) => name,
  howPeopleAsk: (app, channels) =>
    `People find ${app} in the Teams app store and message it${channels ? `, or mention @${app} in a channel` : ''}. ` +
    'The first time they ask, they link their Teams account.',
  // Group chats cannot be chosen, so they are answered only with every channel.
  selectedChannels: 'Group chats are not answered.',
  allChannels: 'Every team and group chat the app is in, now and later.',
  addToChannel: 'To answer in a team, add the app to it in Teams.',
  refusal: teamsRefusal,
  useInstallation: useTeamsInstallation,
};
