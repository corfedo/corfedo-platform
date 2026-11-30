import { infiniteQueryOptions, queryOptions } from '@tanstack/react-query';
import {
  browserApiKeyPolicy,
  browserClientConnections,
  browserDirectory,
  browserMember,
  browserMemberRepositoryAccess,
  browserMembers,
  browserTenant,
} from '../../api/generated';
import { responseData } from '../../api/http';
import { accessKeys, type SecurityScope } from '../../app/security';
import { memberKinds, memberRoles, memberStatuses, type MemberSearch } from '../../routes/search';

export const tenantQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: accessKeys.overview(scope),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserTenant({ client: scope.client, signal })), signal),
  });
/** One page of members for the Members list's URL state. */
export const membersQuery = (scope: SecurityScope, search: MemberSearch) =>
  queryOptions({
    queryKey: accessKeys.members(scope, search),
    queryFn: ({ signal }) =>
      scope.run(
        (signal) =>
          responseData(
            browserMembers({
              client: scope.client,
              signal,
              query: {
                q: search.q,
                role: search.role && memberRoles[search.role],
                status: search.status && memberStatuses[search.status],
                kind: search.kind && memberKinds[search.kind],
                groupId: search.group,
                cursor: search.cursor,
                limit: 50,
              },
            }),
          ),
        signal,
      ),
  });
/** Removed members whose suspension keeps them out, which an administrator may allow to rejoin. */
export const removedMembersQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: [...accessKeys.members(scope, {}), 'removed'] as const,
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserMembers({ client: scope.client, signal, query: { removed: true, limit: 50 } })), signal),
  });
/** One member with their workspace permissions and sources. */
export const memberQuery = (scope: SecurityScope, actorId: string) =>
  queryOptions({
    queryKey: [...scope.key, 'member', actorId] as const,
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserMember({ client: scope.client, signal, path: { actorId } })), signal),
  });
/** One page of a member's access to every repository, then the single repositories matching `q`. */
export const memberRepositoryAccessQuery = (scope: SecurityScope, actorId: string, q: string, cursor?: string) =>
  queryOptions({
    queryKey: [...scope.key, 'member', actorId, 'repository-access', q, cursor] as const,
    queryFn: ({ signal }) =>
      scope.run(
        (signal) =>
          responseData(
            browserMemberRepositoryAccess({
              client: scope.client,
              signal,
              path: { actorId },
              query: { q: q || undefined, cursor, limit: 50 },
            }),
          ),
        signal,
      ),
  });
/** Every page of a member's repository access, for reads that need the whole list. */
export const memberRepositoryAccessAllQuery = (scope: SecurityScope, actorId: string) =>
  infiniteQueryOptions({
    queryKey: [...scope.key, 'member', actorId, 'repository-access-all'] as const,
    initialPageParam: undefined as string | undefined,
    queryFn: ({ pageParam, signal }) =>
      scope.run(
        (signal) =>
          responseData(
            browserMemberRepositoryAccess({ client: scope.client, signal, path: { actorId }, query: { cursor: pageParam, limit: 50 } }),
          ),
        signal,
      ),
    getNextPageParam: (page) => page.nextCursor ?? undefined,
  });
/** One page of the signed-in clients and API keys of one member. */
export const memberConnectionsQuery = (scope: SecurityScope, actorId: string, after?: string) =>
  queryOptions({
    queryKey: [...scope.key, 'member', actorId, 'connections', after] as const,
    queryFn: ({ signal }) =>
      scope.run(
        (signal) =>
          responseData(
            browserClientConnections({ client: scope.client, signal, query: { scope: 'Tenant', actorId, limit: 50, cursor: after } }),
          ),
        signal,
      ),
  });
/** The workspace's API key setting and lifetimes. */
export const apiKeyPolicyQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: [...scope.key, 'api-key-policy'] as const,
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserApiKeyPolicy({ client: scope.client, signal })), signal),
  });

/** The people and service accounts whose name contains `text`, for a Person filter. */
export const findPeople = async (scope: SecurityScope, text: string, signal: AbortSignal) =>
  (
    await scope.run(
      (signal) =>
        responseData(
          browserDirectory({
            client: scope.client,
            signal,
            query: { q: text, kind: ['User', 'ServiceAccount'], limit: 12 },
          }),
        ),
      signal,
    )
  ).entries.map((entry) => ({ value: entry.id, label: entry.name ?? 'Unnamed account' }));
