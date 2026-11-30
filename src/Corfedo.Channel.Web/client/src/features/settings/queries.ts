import { queryOptions, useQuery } from '@tanstack/react-query';
import { browserAiClientAgents, browserAiClientAgentStatus, browserClientPolicy, browserNetworkPolicy } from '../../api/generated';
import { responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import type { SecurityScope } from '../../app/security';
import { tenantQuery } from '../access/queries';

export const settingsKeys = {
  clientPolicy: (scope: SecurityScope) => [...scope.key, 'settings', 'client-policy'] as const,
  clientAgents: (scope: SecurityScope) => [...scope.key, 'settings', 'client-agents'] as const,
  clientAgentStatus: (scope: SecurityScope) => [...scope.key, 'settings', 'client-agents', 'status'] as const,
  networkPolicy: (scope: SecurityScope) => [...scope.key, 'settings', 'network-policy'] as const,
};

/** The workspace's network allowlist and the caller's address as Corfedo sees it, for administrators. */
export const networkPolicyQuery = (scope: SecurityScope, enabled = true) =>
  queryOptions({
    queryKey: settingsKeys.networkPolicy(scope),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserNetworkPolicy({ client: scope.client, signal })), signal),
    enabled,
  });

/** The workspace's client policy with the client catalogue, for administrators. */
export const clientPolicyQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: settingsKeys.clientPolicy(scope),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserClientPolicy({ client: scope.client, signal })), signal),
  });

/** Corfedo AI per client channel with each channel's profile, for AI administrators. */
export const clientAgentsQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: settingsKeys.clientAgents(scope),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserAiClientAgents({ client: scope.client, signal })), signal),
  });

/** Which client channels Corfedo AI answers on, for every member. */
export const clientAgentStatusQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: settingsKeys.clientAgentStatus(scope),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserAiClientAgentStatus({ client: scope.client, signal })), signal),
  });

/**
 * The workspace's allowed networks when the caller may read them: null for any network, undefined when the caller cannot read the list or
 * it has not loaded.
 */
export function useWorkspaceNetworks(): readonly string[] | null | undefined {
  const scope = useSecurityScope();
  const permissions = useQuery(tenantQuery(scope)).data?.permissions ?? [];
  const readable = permissions.includes('ClientApplicationsRead') || permissions.includes('SignInRead');
  const policy = useQuery(networkPolicyQuery(scope, readable)).data;
  return readable && policy ? (policy.networks ?? null) : undefined;
}
