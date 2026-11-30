import { queryOptions } from '@tanstack/react-query';
import { browserContext, browserContexts, browserRepositoryDirectory } from '../../api/generated';
import { responseData } from '../../api/http';
import type { SecurityScope } from '../../app/security';

export const contextKeys = {
  all: (scope: SecurityScope) => [...scope.key, 'contexts'] as const,
  list: (scope: SecurityScope) => [...contextKeys.all(scope), 'list'] as const,
  context: (scope: SecurityScope, contextId: string) => [...contextKeys.all(scope), 'context', contextId] as const,
  repositories: (scope: SecurityScope, q: string) => [...scope.key, 'context-repositories', q] as const,
};

/** The caller's contexts, then the workspace contexts, each by name. */
export const contextsQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: contextKeys.list(scope),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserContexts({ client: scope.client, signal })), signal),
  });
export const contextQuery = (scope: SecurityScope, contextId: string) =>
  queryOptions({
    queryKey: contextKeys.context(scope, contextId),
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserContext({ client: scope.client, signal, path: { contextId } })), signal),
  });

/** The repositories the caller can identify whose name contains the text, to add to a context. */
export const repositoriesQuery = (scope: SecurityScope, q: string) =>
  queryOptions({
    queryKey: contextKeys.repositories(scope, q),
    queryFn: ({ signal }) =>
      scope.run(
        (signal) => responseData(browserRepositoryDirectory({ client: scope.client, signal, query: { q: q || undefined, limit: 20 } })),
        signal,
      ),
  });

/** Refreshes every context read. The scope may have been left meanwhile. */
export function refreshContexts(scope: SecurityScope) {
  if (!scope.signal.aborted) void scope.queries.invalidateQueries({ queryKey: contextKeys.all(scope) });
}
