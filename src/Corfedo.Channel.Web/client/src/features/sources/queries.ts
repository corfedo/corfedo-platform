import { queryOptions } from '@tanstack/react-query';
import {
  browserDiscoveryRuleEntries,
  browserDiscoveryRules,
  browserForgeConnection,
  browserForgeConnections,
  browserSyncActivity,
  type BrowserSyncActivity,
  type BrowserSyncKind,
} from '../../api/generated';
import { responseData } from '../../api/http';
import type { SecurityScope } from '../../app/security';

export const sourceKeys = {
  all: (scope: SecurityScope) => [...scope.key, 'sources'] as const,
  connections: (scope: SecurityScope) => [...sourceKeys.all(scope), 'connections'] as const,
  connection: (scope: SecurityScope, connectionId: string) => [...sourceKeys.all(scope), 'connection', connectionId] as const,
  rules: (scope: SecurityScope) => [...sourceKeys.all(scope), 'rules'] as const,
  entries: (scope: SecurityScope, ruleId: string) => [...sourceKeys.all(scope), 'entries', ruleId] as const,
  activity: (scope: SecurityScope, filter: ActivityFilter) => [...sourceKeys.all(scope), 'activity', filter] as const,
};
export type ActivityFilter = { connectionId?: string; ruleId?: string; kind?: BrowserSyncKind };

// Active runs are followed at this interval.
const activityRefresh = 3_000;

export const connectionsQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: sourceKeys.connections(scope),
    queryFn: ({ signal }) =>
      scope
        .run((signal) => responseData(browserForgeConnections({ client: scope.client, signal })), signal)
        .then((result) => result.connections),
  });
export const connectionQuery = (scope: SecurityScope, connectionId: string) =>
  queryOptions({
    queryKey: sourceKeys.connection(scope, connectionId),
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserForgeConnection({ client: scope.client, signal, path: { connectionId } })), signal),
  });
/** The tenant's rules (at most 100); pages filter them by connection. */
export const rulesQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: sourceKeys.rules(scope),
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserDiscoveryRules({ client: scope.client, signal })), signal).then((result) => result.rules),
  });
export const entriesQuery = (scope: SecurityScope, ruleId: string) =>
  queryOptions({
    queryKey: sourceKeys.entries(scope, ruleId),
    queryFn: ({ signal }) =>
      scope
        .run((signal) => responseData(browserDiscoveryRuleEntries({ client: scope.client, signal, path: { ruleId } })), signal)
        .then((result) => result.entries),
  });
/** Discovery and change-check runs newest first; refreshes while a listed run is active, so progress follows the server. */
export const activityQuery = (scope: SecurityScope, filter: ActivityFilter, cursor?: string) =>
  queryOptions({
    queryKey: [...sourceKeys.activity(scope, filter), cursor],
    queryFn: ({ signal }) =>
      scope.run(
        (signal) => responseData(browserSyncActivity({ client: scope.client, signal, query: { ...filter, cursor, limit: 20 } })),
        signal,
      ),
    refetchInterval: (query) =>
      (query.state.data as BrowserSyncActivity | undefined)?.runs.some((run) => run.status === 'Active') ? activityRefresh : false,
  });

/** Refreshes every sources read after a change; the scope may have been left meanwhile. */
export function refreshSources(scope: SecurityScope) {
  if (!scope.signal.aborted) void scope.queries.invalidateQueries({ queryKey: sourceKeys.all(scope) });
}
