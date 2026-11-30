import { queryOptions } from '@tanstack/react-query';
import { browserGroup, browserGroupMembers, browserGroups } from '../../api/generated';
import { responseData } from '../../api/http';
import type { SecurityScope } from '../../app/security';
import type { GroupSearch } from '../../routes/search';

export const groupKeys = {
  all: (scope: SecurityScope) => [...scope.key, 'groups'] as const,
  list: (scope: SecurityScope, search: GroupSearch) => [...groupKeys.all(scope), 'list', search] as const,
  group: (scope: SecurityScope, groupId: string) => [...groupKeys.all(scope), 'group', groupId] as const,
  members: (scope: SecurityScope, groupId: string, q: string, cursor?: string) =>
    [...groupKeys.all(scope), 'members', groupId, q, cursor] as const,
};

/** One page of the groups list for the URL's search and cursor. */
export const groupsQuery = (scope: SecurityScope, search: GroupSearch) =>
  queryOptions({
    queryKey: groupKeys.list(scope, search),
    queryFn: ({ signal }) =>
      scope.run(
        (signal) => responseData(browserGroups({ client: scope.client, signal, query: { q: search.q, cursor: search.cursor, limit: 50 } })),
        signal,
      ),
  });
export const groupQuery = (scope: SecurityScope, groupId: string) =>
  queryOptions({
    queryKey: groupKeys.group(scope, groupId),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserGroup({ client: scope.client, signal, path: { groupId } })), signal),
  });
/** One page of a group's members matching `q`. */
export const groupMembersQuery = (scope: SecurityScope, groupId: string, q = '', cursor?: string) =>
  queryOptions({
    queryKey: groupKeys.members(scope, groupId, q, cursor),
    queryFn: ({ signal }) =>
      scope.run(
        (signal) =>
          responseData(
            browserGroupMembers({ client: scope.client, signal, path: { groupId }, query: { q: q || undefined, cursor, limit: 50 } }),
          ),
        signal,
      ),
  });

/** Groups whose name matches `text`, for a filter's completions. */
export async function findGroups(scope: SecurityScope, text: string, signal: AbortSignal) {
  return (await scope.run((signal) => responseData(browserGroups({ client: scope.client, signal, query: { q: text, limit: 12 } })), signal))
    .groups;
}

/** Refreshes every read a group change can affect: groups, members' groups and repository access. The scope may have been left meanwhile. */
export function refreshGroups(scope: SecurityScope) {
  if (!scope.signal.aborted) void scope.queries.invalidateQueries({ queryKey: scope.key });
}
