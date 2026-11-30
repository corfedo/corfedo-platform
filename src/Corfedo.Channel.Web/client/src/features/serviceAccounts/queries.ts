import { queryOptions } from '@tanstack/react-query';
import { browserServiceAccount, browserServiceAccounts, type BrowserApiKeyPolicy, type BrowserServiceAccount } from '../../api/generated';
import { responseData } from '../../api/http';
import type { SecurityScope } from '../../app/security';
import type { ApiKeyPolicyView } from '../connect/ApiKeyForm';
import { timeSpanDays } from '../connect/policy';

export const serviceAccountKeys = {
  all: (scope: SecurityScope) => [...scope.key, 'service-accounts'] as const,
  one: (scope: SecurityScope, actorId: string) => [...serviceAccountKeys.all(scope), actorId] as const,
};

/** The workspace's service accounts, page by page. */
/** One page of the service accounts after the URL's cursor. */
export const serviceAccountsQuery = (scope: SecurityScope, after?: string) =>
  queryOptions({
    queryKey: [...serviceAccountKeys.all(scope), 'list', after] as const,
    queryFn: ({ signal }) =>
      scope.run(
        (signal) => responseData(browserServiceAccounts({ client: scope.client, signal, query: { cursor: after, limit: 50 } })),
        signal,
      ),
  });

export const serviceAccountQuery = (scope: SecurityScope, actorId: string) =>
  queryOptions({
    queryKey: serviceAccountKeys.one(scope, actorId),
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserServiceAccount({ client: scope.client, signal, path: { actorId } })), signal),
  });

/** Refreshes every read a service account change can affect; the scope may have been left meanwhile. */
export function refreshServiceAccounts(scope: SecurityScope) {
  if (!scope.signal.aborted) void scope.queries.invalidateQueries({ queryKey: scope.key });
}

/** How a service account reaches repositories: Admin or Reader on every repository, or Reader on the repositories it lists. */
export type AccessMode = 'admin' | 'reader' | 'selected';
export const accessMode = (account: Pick<BrowserServiceAccount, 'tenantRoles'>): AccessMode =>
  account.tenantRoles.includes('RepositoryAdministrator')
    ? 'admin'
    : account.tenantRoles.includes('RepositoryReader')
      ? 'reader'
      : 'selected';
export const accessModeLabels: Record<AccessMode, string> = {
  admin: 'Repository administrator',
  reader: 'Reader on every repository',
  selected: 'Reader on selected repositories',
};
export const accessModeHints: Record<AccessMode, string> = {
  admin: 'Sources and repositories, and Admin on every repository.',
  reader: 'Code, dependencies, security findings and indexing status of every repository.',
  selected: 'Reader only on the repositories you choose.',
};
export const rolesOf = (mode: AccessMode) =>
  mode === 'admin' ? ['RepositoryAdministrator' as const] : mode === 'reader' ? ['RepositoryReader' as const] : [];

/** The key lifetimes for service account keys: the personal default within the service maximum, if the workspace sets one. */
export function serviceKeyPolicy(policy: BrowserApiKeyPolicy): ApiKeyPolicyView {
  const maximum = policy.serviceMaximumLifetime ? timeSpanDays(policy.serviceMaximumLifetime) : undefined;
  const preferred = timeSpanDays(policy.personalDefaultLifetime);
  return {
    enabled: true,
    defaultLifetimeDays: maximum === undefined ? preferred : Math.min(preferred, maximum),
    maximumLifetimeDays: maximum,
  };
}
