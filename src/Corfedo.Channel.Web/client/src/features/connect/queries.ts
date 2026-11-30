import { queryOptions } from '@tanstack/react-query';
import {
  browserApiKeyRepositoryChoices,
  browserCheckApiKeyRepositories,
  browserClientAccess,
  browserClientConnections,
  browserPersonalApiKeyPolicy,
  type BrowserClientConnectionKind,
} from '../../api/generated';
import { responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import type { SecurityScope } from '../../app/security';
import type { ChoiceSource } from '../access/Selection';

export const connectKeys = {
  policy: (scope: SecurityScope) => [...scope.key, 'personal-api-key-policy'] as const,
  connections: (scope: SecurityScope) => [...scope.key, 'own-client-connections'] as const,
  access: (scope: SecurityScope) => [...scope.key, 'client-access'] as const,
  choices: (scope: SecurityScope, capabilities: string[], actorId?: string) =>
    [...scope.key, 'api-key-choices', actorId ?? null, [...capabilities].sort()] as const,
  hidden: (scope: SecurityScope, capabilities: string[], actorId: string) =>
    [...scope.key, 'api-key-hidden-repositories', actorId, [...capabilities].sort()] as const,
  check: (scope: SecurityScope, capabilities: string[], ids: string[], actorId?: string) =>
    [...scope.key, 'api-key-repository-check', actorId ?? null, [...capabilities].sort(), [...ids].sort()] as const,
};

export const personalPolicyQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: connectKeys.policy(scope),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserPersonalApiKeyPolicy({ client: scope.client, signal })), signal),
  });

/** Which channels and MCP clients the workspace admits. */
export const clientAccessQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: connectKeys.access(scope),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserClientAccess({ client: scope.client, signal })), signal),
  });

/** The caller's own connections of one kind in this tenant, page by page. */
/** One page of the caller's own connections of one kind. */
export const ownConnectionsQuery = (scope: SecurityScope, kind: BrowserClientConnectionKind, after?: string) =>
  queryOptions({
    queryKey: [...connectKeys.connections(scope), kind, after] as const,
    queryFn: ({ signal }) =>
      scope.run(
        (signal) =>
          responseData(browserClientConnections({ client: scope.client, signal, query: { scope: 'Own', kind, limit: 50, cursor: after } })),
        signal,
      ),
  });

/** Whether the caller has ever signed in a client in this tenant, revoked connections included; one row answers it. */
export const hasSignedInClientQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: [...connectKeys.connections(scope), 'Interactive', 'any'] as const,
    queryFn: ({ signal }) =>
      scope
        .run(
          (signal) =>
            responseData(
              browserClientConnections({ client: scope.client, signal, query: { scope: 'Own', kind: 'Interactive', limit: 1 } }),
            ),
          signal,
        )
        .then((page) => page.connections.length > 0),
  });

/** Whether the caller has ever connected a client in this tenant, by signing it in or with an API key; one row answers it. */
export const hasClientConnectionQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: [...connectKeys.connections(scope), 'any'] as const,
    queryFn: ({ signal }) =>
      scope
        .run(
          (signal) => responseData(browserClientConnections({ client: scope.client, signal, query: { scope: 'Own', limit: 1 } })),
          signal,
        )
        .then((page) => page.connections.length > 0),
  });

/**
 * Repositories a key with `capabilities` may be limited to, by name: the caller's own, or for the service account `actorId` its
 * repositories that the caller can see.
 */
export function useApiKeyRepositorySource(capabilities: string[], actorId?: string): ChoiceSource {
  const scope = useSecurityScope();
  return {
    key: connectKeys.choices(scope, capabilities, actorId),
    placeholder: 'Search repositories',
    empty: (q) => (q ? 'No repository matches.' : 'No repositories available.'),
    load: async (q, cursor, signal) => {
      const page = await scope.run(
        (signal) =>
          responseData(
            browserApiKeyRepositoryChoices({ client: scope.client, signal, query: { capabilities, actorId, q: q || undefined, cursor } }),
          ),
        signal,
      );
      return { choices: page.repositories.map((x) => ({ id: x.repositoryId, name: x.name })), nextCursor: page.nextCursor };
    },
  };
}

/** How many of the service account's repositories for these capabilities the caller cannot see. */
export const hiddenKeyRepositoriesQuery = (scope: SecurityScope, capabilities: string[], actorId: string) =>
  queryOptions({
    queryKey: connectKeys.hidden(scope, capabilities, actorId),
    queryFn: ({ signal }) =>
      scope
        .run(
          (signal) => responseData(browserApiKeyRepositoryChoices({ client: scope.client, signal, query: { capabilities, actorId } })),
          signal,
        )
        .then((page) => page.hiddenRepositoryCount ?? 0),
  });

/** Which of the chosen repositories a key with `capabilities` may not be limited to, by the rule key creation applies. */
export const keyRepositoryCheckQuery = (scope: SecurityScope, capabilities: string[], ids: string[], actorId?: string) =>
  queryOptions({
    queryKey: connectKeys.check(scope, capabilities, ids, actorId),
    // The check is a POST, so it carries the session's antiforgery token like every other POST.
    queryFn: ({ signal }) =>
      scope
        .run(
          (signal) =>
            responseData(
              browserCheckApiKeyRepositories({
                client: scope.client,
                signal,
                headers: scope.headers,
                body: { actorId, capabilities, repositoryIds: ids },
              }),
            ),
          signal,
        )
        .then((result) => new Set(result.unavailableRepositoryIds)),
  });
