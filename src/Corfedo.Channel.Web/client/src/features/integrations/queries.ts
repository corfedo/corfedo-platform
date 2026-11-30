import { queryOptions, useQuery, type UseQueryResult } from '@tanstack/react-query';
import {
  browserAccountLinks,
  browserIntegration,
  browserIntegrationChannels,
  browserIntegrationDeliveryHealth,
  browserIntegrationLinks,
  browserIntegrations,
  browserLinkRequest,
  browserSlackApp,
  browserSlackApps,
  browserTeamsApp,
  browserTeamsApps,
  browserTeamsBinding,
  browserTeamsBindings,
  browserTeamsIntegration,
} from '../../api/generated';
import { responseData } from '../../api/http';
import type { BrowserIntegrationProvider } from '../../api/generated';
import { useSecurityScope } from '../../app/context';
import type { SecurityScope } from '../../app/security';
import type { ProviderApp } from './providers/provider';

export const linkKeys = {
  links: (scope: SecurityScope) => [...scope.key, 'account-links'] as const,
  request: (scope: SecurityScope, requestId: string) => [...scope.key, 'link-request', requestId] as const,
};

/** The caller's external account links in this workspace. */
export const accountLinksQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: linkKeys.links(scope),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserAccountLinks({ client: scope.client, signal })), signal),
  });

export const linkRequestQuery = (scope: SecurityScope, requestId: string) =>
  queryOptions({
    queryKey: linkKeys.request(scope, requestId),
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserLinkRequest({ client: scope.client, signal, path: { requestId } })), signal),
  });

export const integrationKeys = {
  all: (scope: SecurityScope) => [...scope.key, 'integrations'] as const,
  installations: (scope: SecurityScope, uninstalled: boolean) => [...integrationKeys.all(scope), 'installations', uninstalled] as const,
  installation: (scope: SecurityScope, installationId: string) => [...integrationKeys.all(scope), 'installation', installationId] as const,
  health: (scope: SecurityScope, installationId: string) => [...integrationKeys.all(scope), 'health', installationId] as const,
  links: (scope: SecurityScope, installationId: string) => [...integrationKeys.all(scope), 'links', installationId] as const,
  channels: (scope: SecurityScope, installationId: string) => [...integrationKeys.all(scope), 'channels', installationId] as const,
  apps: (scope: SecurityScope) => [...integrationKeys.all(scope), 'apps'] as const,
  app: (scope: SecurityScope, appId: string) => [...integrationKeys.all(scope), 'app', appId] as const,
  teamsApps: (scope: SecurityScope) => [...integrationKeys.all(scope), 'teams-apps'] as const,
  teamsApp: (scope: SecurityScope, appId: string) => [...integrationKeys.all(scope), 'teams-app', appId] as const,
  teamsBindings: (scope: SecurityScope) => [...integrationKeys.all(scope), 'teams-bindings'] as const,
  teamsBinding: (scope: SecurityScope, pendingBindingId: string) =>
    [...integrationKeys.all(scope), 'teams-binding', pendingBindingId] as const,
  teamsInstallation: (scope: SecurityScope, installationId: string) =>
    [...integrationKeys.all(scope), 'teams-installation', installationId] as const,
};

/** The installed integrations, or the uninstalled ones. */
export const integrationsQuery = (scope: SecurityScope, uninstalled = false) =>
  queryOptions({
    queryKey: integrationKeys.installations(scope, uninstalled),
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserIntegrations({ client: scope.client, signal, query: { uninstalled } })), signal),
  });

export const integrationQuery = (scope: SecurityScope, installationId: string) =>
  queryOptions({
    queryKey: integrationKeys.installation(scope, installationId),
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserIntegration({ client: scope.client, signal, path: { installationId } })), signal),
  });

/** The settings only a Teams integration has. */
export const teamsInstallationQuery = (scope: SecurityScope, installationId: string) =>
  queryOptions({
    queryKey: integrationKeys.teamsInstallation(scope, installationId),
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserTeamsIntegration({ client: scope.client, signal, path: { installationId } })), signal),
  });

/** Delivery health refreshes every 30 seconds while the page is open. */
export const deliveryHealthInterval = 30_000;

export const deliveryHealthQuery = (scope: SecurityScope, installationId: string) =>
  queryOptions({
    queryKey: integrationKeys.health(scope, installationId),
    queryFn: ({ signal }) =>
      scope.run(
        (signal) => responseData(browserIntegrationDeliveryHealth({ client: scope.client, signal, path: { installationId } })),
        signal,
      ),
    refetchInterval: deliveryHealthInterval,
  });

/** One page of an installation's linked accounts. */
export const integrationLinksQuery = (scope: SecurityScope, installationId: string, cursor?: string) =>
  queryOptions({
    queryKey: [...integrationKeys.links(scope, installationId), cursor],
    queryFn: ({ signal }) =>
      scope.run(
        (signal) =>
          responseData(browserIntegrationLinks({ client: scope.client, signal, path: { installationId }, query: { cursor, limit: 50 } })),
        signal,
      ),
  });

/** The channels the installation's app can see, read from Slack; kept for five minutes, since every read calls Slack. */
export const integrationChannelsQuery = (scope: SecurityScope, installationId: string) =>
  queryOptions({
    queryKey: integrationKeys.channels(scope, installationId),
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserIntegrationChannels({ client: scope.client, signal, path: { installationId } })), signal),
    staleTime: 5 * 60_000,
  });

export const slackAppsQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: integrationKeys.apps(scope),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserSlackApps({ client: scope.client, signal })), signal),
  });

export const slackAppQuery = (scope: SecurityScope, appId: string) =>
  queryOptions({
    queryKey: integrationKeys.app(scope, appId),
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserSlackApp({ client: scope.client, signal, path: { appId } })), signal),
  });

export const teamsAppsQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: integrationKeys.teamsApps(scope),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserTeamsApps({ client: scope.client, signal })), signal),
  });

export const teamsAppQuery = (scope: SecurityScope, appId: string) =>
  queryOptions({
    queryKey: integrationKeys.teamsApp(scope, appId),
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserTeamsApp({ client: scope.client, signal, path: { appId } })), signal),
  });

/** The caller's consent requests that wait for a Microsoft administrator or for confirmation. */
export const teamsBindingsQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: integrationKeys.teamsBindings(scope),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserTeamsBindings({ client: scope.client, signal })), signal),
  });

export const teamsBindingQuery = (scope: SecurityScope, pendingBindingId: string) =>
  queryOptions({
    queryKey: integrationKeys.teamsBinding(scope, pendingBindingId),
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserTeamsBinding({ client: scope.client, signal, path: { pendingBindingId } })), signal),
  });

/** Refreshes every integration read; installation state follows app changes and the other way round. The scope may have been left meanwhile. */
export function refreshIntegrations(scope: SecurityScope) {
  if (!scope.signal.aborted) void scope.queries.invalidateQueries({ queryKey: integrationKeys.all(scope) });
}

/** Each provider's apps, as the pages that list, choose or set up apps need them; a provider without its query does not compile. */
export function useProviderApps(): Record<BrowserIntegrationProvider, UseQueryResult<readonly ProviderApp[]>> {
  const scope = useSecurityScope();
  return {
    Slack: useQuery({ ...slackAppsQuery(scope), select: (data) => data.apps }),
    Teams: useQuery({ ...teamsAppsQuery(scope), select: (data) => data.apps }),
  };
}
