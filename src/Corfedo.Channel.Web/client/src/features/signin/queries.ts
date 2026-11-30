import { queryOptions } from '@tanstack/react-query';
import {
  browserScimCoverage,
  browserScimDetachment,
  browserScimProvisioning,
  browserSignInConnection,
  browserSignInConnections,
  type BrowserSignInState,
} from '../../api/generated';
import { responseData } from '../../api/http';
import type { SecurityScope } from '../../app/security';
import { tenantQuery } from '../access/queries';

export const signInKeys = {
  all: (scope: SecurityScope) => [...scope.key, 'sign-in'] as const,
  connections: (scope: SecurityScope) => [...signInKeys.all(scope), 'connections'] as const,
  connection: (scope: SecurityScope, connectionId: string) => [...signInKeys.all(scope), 'connection', connectionId] as const,
  provisioning: (scope: SecurityScope, connectionId: string) => [...signInKeys.all(scope), 'provisioning', connectionId] as const,
  coverage: (scope: SecurityScope, connectionId: string, directoryId: string) =>
    [...signInKeys.provisioning(scope, connectionId), 'coverage', directoryId] as const,
  detachment: (scope: SecurityScope, connectionId: string, directoryId: string) =>
    [...signInKeys.provisioning(scope, connectionId), 'detachment', directoryId] as const,
};

export const signInConnectionsQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: signInKeys.connections(scope),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserSignInConnections({ client: scope.client, signal })), signal),
  });
export const signInConnectionQuery = (scope: SecurityScope, connectionId: string) =>
  queryOptions({
    queryKey: signInKeys.connection(scope, connectionId),
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserSignInConnection({ client: scope.client, signal, path: { connectionId } })), signal),
  });
export const provisioningQuery = (scope: SecurityScope, connectionId: string) =>
  queryOptions({
    queryKey: signInKeys.provisioning(scope, connectionId),
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserScimProvisioning({ client: scope.client, signal, path: { connectionId } })), signal),
  });
/** The members a directory covers without a directory user: those Required keeps out, at the access revision a confirmation names. */
export const coverageQuery = (scope: SecurityScope, connectionId: string, directoryId: string) =>
  queryOptions({
    queryKey: signInKeys.coverage(scope, connectionId, directoryId),
    queryFn: ({ signal }) =>
      scope.run(
        (signal) => responseData(browserScimCoverage({ client: scope.client, signal, path: { connectionId, directoryId } })),
        signal,
      ),
  });
/** What detaching a directory changes, listed at the access revision the detachment confirms. */
export const detachmentQuery = (scope: SecurityScope, connectionId: string, directoryId: string) =>
  queryOptions({
    queryKey: signInKeys.detachment(scope, connectionId, directoryId),
    queryFn: ({ signal }) =>
      scope.run(
        (signal) => responseData(browserScimDetachment({ client: scope.client, signal, path: { connectionId, directoryId } })),
        signal,
      ),
  });

/** Refreshes every sign-in read and the workspace overview after a change; the scope may have been left meanwhile. */
export function refreshSignIn(scope: SecurityScope) {
  if (scope.signal.aborted) return;
  void scope.queries.invalidateQueries({ queryKey: signInKeys.all(scope) });
  void scope.queries.invalidateQueries({ queryKey: tenantQuery(scope).queryKey });
}

export const stateLabels: Record<BrowserSignInState, string> = {
  Draft: 'Draft',
  Tested: 'Tested',
  Enabled: 'Enabled',
  Disabled: 'Disabled',
};
export const stateVariant = (state: BrowserSignInState) => (state === 'Enabled' ? 'success' : state === 'Disabled' ? 'outline' : 'warning');

/** Starts a test sign-in of the connection's candidate; the provider returns to the connection page. */
export function startTest(connectionId: string) {
  const returnUrl = `/settings/sign-in/${connectionId}`;
  window.location.assign(`/web-api/settings/sign-in/${connectionId}/test?returnUrl=${encodeURIComponent(returnUrl)}`);
}

/** The Provisioning page of a connection, which a proof sign-in returns to. */
export const provisioningPath = (connectionId: string) => `/settings/sign-in/${connectionId}/provisioning`;

/** Starts the proof of a directory: a sign-in through the connection by the current administrator; the provider returns to the Provisioning page. */
export function startProof(connectionId: string, directoryId: string) {
  window.location.assign(
    `/web-api/settings/sign-in/${connectionId}/provisioning/${directoryId}/proof?returnUrl=${encodeURIComponent(provisioningPath(connectionId))}`,
  );
}
