import { queryOptions } from '@tanstack/react-query';
import { browserConversations, browserRepositoryDirectory, browserSecurityAdvisoryCompletions } from '../../../api/generated';
import { responseData } from '../../../api/http';
import type { SecurityScope } from '../../security';
import { conversationKeys } from '../../../features/conversations/data/queries';
import { paletteLimit } from './items';

/** Repositories whose name contains `q`, as many as the palette shows. */
export const paletteRepositoriesQuery = (scope: SecurityScope, q: string) =>
  queryOptions({
    queryKey: [...scope.key, 'palette-repositories', q] as const,
    queryFn: ({ signal }) =>
      scope.run(
        (signal) => responseData(browserRepositoryDirectory({ client: scope.client, signal, query: { q, limit: paletteLimit } })),
        signal,
      ),
  });

/** Conversations whose title contains `q`, as many as the palette shows; listed under the conversation lists so renames refresh it. */
export const paletteConversationsQuery = (scope: SecurityScope, q: string) =>
  queryOptions({
    queryKey: [...conversationKeys.lists(scope), 'palette', q] as const,
    queryFn: ({ signal }) =>
      scope.run(
        (signal) => responseData(browserConversations({ client: scope.client, signal, query: { q, limit: paletteLimit } })),
        signal,
      ),
  });

/** Advisories whose ID or alias starts with `q`, as many as the palette shows. */
export const paletteAdvisoriesQuery = (scope: SecurityScope, q: string) =>
  queryOptions({
    queryKey: [...scope.key, 'palette-advisories', q] as const,
    queryFn: ({ signal }) =>
      scope.run(
        (signal) =>
          responseData(
            browserSecurityAdvisoryCompletions({
              client: scope.client,
              signal,
              query: { purpose: 'Explore', prefix: q, limit: paletteLimit },
            }),
          ),
        signal,
      ),
  });
