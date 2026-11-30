import { AlertTriangleIcon } from 'lucide-react';
import { browserRemoveSlackApp, type BrowserDeliveryHealth, type BrowserIntegration } from '../../../api/generated';
import { responseData } from '../../../api/http';
import { useWriteAction } from '../../../app/writeAction';
import { Callout, Failure } from '../../../components/Primitives';
import { SettingRow } from '../../../components/corfedo/SettingRows';
import { WriteButton, WriteMenuItem } from '../../../components/corfedo/WriteButton';
import { useInstall } from '../parts';
import { providerNames } from './names';
import type { FailureText, IntegrationProviderUi } from './provider';

// Slack's delivery error codes that an administrator can act on; any other code is shown as Slack reported it.
const refusals: Record<string, string> = {
  ratelimited: 'Slack limited the request rate.',
  channel_not_found: 'Slack could not find the conversation.',
  not_in_channel: 'The app is not in the channel.',
  is_archived: 'The channel is archived.',
  invalid_auth: 'Slack rejected the app’s token.',
  token_revoked: 'Slack rejected the app’s token.',
  account_inactive: 'Slack rejected the app’s token.',
  missing_scope: 'Slack permissions are out of date.',
};

export function slackRefusal(code: string): FailureText {
  return refusals[code] ? { text: refusals[code] } : { text: 'Slack refused it:', code };
}

/** Whether Corfedo is connected in Socket Mode; an app with a request URL has no connection to show. */
function SocketRows({ health }: { health: BrowserDeliveryHealth }) {
  const connections = health.socketConnections == null ? undefined : Number(health.socketConnections);
  if (connections === undefined) return null;
  return (
    <SettingRow
      name="Socket Mode"
      value={
        connections === 0 ? (
          <span className="inline-flex items-center gap-1.5 text-foreground">
            <AlertTriangleIcon className="size-4 shrink-0 text-warning" aria-hidden="true" />
            Not connected. Requests from Slack wait until Corfedo connects.
          </span>
        ) : (
          <span>
            Connected <span className="text-muted-foreground">· {connections === 1 ? '1 connection' : `${connections} connections`}</span>
          </span>
        )
      }
    />
  );
}

/**
 * Reconnecting renews the installation's token and grants what the app needs now, in the installation's own workspace: a menu action while the
 * app is enabled, and the callout of an installation that needs it. Installing grants the scopes the install asks for, whether or not the
 * app's settings in Slack list them.
 */
function useSlackInstallation(entry: BrowserIntegration, writable: boolean) {
  const write = useWriteAction('IntegrationsWrite');
  const install = useInstall();
  const { status, missingScopes, app, installationId } = entry.summary;
  const reconnect = () => install.mutate({ appId: app.appId, installationId });
  const opening = install.isPending || install.isSuccess;
  const button = (
    <WriteButton action={write} variant="outline" className="border-current bg-transparent" disabled={opening} onClick={reconnect}>
      {opening ? 'Opening Slack…' : 'Reconnect'}
    </WriteButton>
  );
  const callout =
    status === 'ReauthorizationRequired' ? (
      <Callout tone="danger" className="mb-8" title="Slack no longer accepts this connection." action={writable && button}>
        Reconnect to continue. Settings and linked accounts are kept.
      </Callout>
    ) : status === 'Active' && missingScopes.length > 0 ? (
      <Callout tone="warning" className="mb-8" title="Slack permissions are out of date." action={writable && button}>
        Reconnect to grant what Corfedo now needs. Settings and linked accounts are kept.
      </Callout>
    ) : undefined;
  return {
    menuItems: !app.disabled && (
      <WriteMenuItem action={write} disabled={opening} onSelect={reconnect}>
        Reconnect
      </WriteMenuItem>
    ),
    callout,
    notice: install.isError ? <Failure error={install.error} title="Slack could not be opened" /> : undefined,
  };
}

export const slack: IntegrationProviderUi = {
  name: providerNames.Slack,
  line: 'People ask Corfedo in Slack and get answers with their own access.',
  chat: 'Slack',
  signIn: 'Slack',
  workspace: 'Slack workspace',
  workspaceId: 'Workspace ID',
  peopleWorkspace: 'Slack workspace',
  account: 'Slack account',
  app: 'Slack app',
  ownApp: 'Your Slack app',
  setUp: 'Set up Slack',
  addTo: 'Add to a Slack workspace',
  addToAnother: 'Add to another Slack workspace',
  notAdded: 'Not added to a Slack workspace yet.',
  // One Slack app serves any number of Slack workspaces.
  canAdd: () => true,
  routes: {
    newApp: '/settings/integrations/slack/apps/new',
    app: '/settings/integrations/slack/apps/$appId',
    add: '/settings/integrations/slack/apps/$appId/install',
  },
  removeApp: (scope, app) =>
    scope.run((signal) =>
      responseData(
        browserRemoveSlackApp({
          client: scope.client,
          signal,
          headers: scope.headers,
          path: { appId: app.appId },
          body: { expectedRevision: app.revision },
        }),
      ),
    ),
  appRemoved: 'Its credentials are deleted from Corfedo. Delete the app in Slack too if you no longer need it.',
  channelName: (name) => `#${name}`,
  howPeopleAsk: (app, channels) =>
    `People message ${app} in Slack${channels ? `, or mention @${app} in a channel` : ''}. ` +
    'The first time they ask, they link their Slack account.',
  allChannels: 'Including channels the app joins later.',
  addToChannel: 'In Slack, add the app to a channel to answer there.',
  refusal: slackRefusal,
  HealthRows: SocketRows,
  useInstallation: useSlackInstallation,
};
