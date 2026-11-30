import { infiniteQueryOptions, queryOptions } from '@tanstack/react-query';
import {
  browserAiUsage,
  browserAvailableAiProfiles,
  browserCancelAgentRun,
  browserConversation,
  browserConversationFileContent,
  browserConversationFiles,
  browserConversations,
  browserDeleteConversation,
  browserRenameConversation,
  browserRepositoryDirectory,
  browserRetryAgentRun,
  browserStartAgentRun,
  type BrowserAgentRunStart,
} from '../../../api/generated';
import { responseData } from '../../../api/http';
import type { SecurityScope } from '../../../app/security';
import { sourceFilter, type ThreadSource } from '../url';

/** Messages per page of a thread read; earlier pages load on demand. */
export const threadPageSize = 20;
/** The sidebar lists this many recently active threads. */
export const recentLimit = 20;

export const conversationKeys = {
  all: (scope: SecurityScope) => [...scope.key, 'conversations'] as const,
  lists: (scope: SecurityScope) => [...conversationKeys.all(scope), 'list'] as const,
  thread: (scope: SecurityScope, conversationId: string) => [...conversationKeys.all(scope), 'thread', conversationId] as const,
  files: (scope: SecurityScope, conversationId: string) => [...conversationKeys.all(scope), 'files', conversationId] as const,
  profiles: (scope: SecurityScope) => [...scope.key, 'ai-profiles'] as const,
  usage: (scope: SecurityScope) => [...scope.key, 'ai-usage'] as const,
  repositories: (scope: SecurityScope, q: string) => [...scope.key, 'conversation-repositories', q] as const,
};

export const profilesQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: conversationKeys.profiles(scope),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserAvailableAiProfiles({ client: scope.client, signal })), signal),
  });

export const usageQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: conversationKeys.usage(scope),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserAiUsage({ client: scope.client, signal })), signal),
  });

/** The most recently active Web threads, for the sidebar. */
export const recentQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: [...conversationKeys.lists(scope), 'recent'] as const,
    queryFn: ({ signal }) =>
      scope.run(
        (signal) => responseData(browserConversations({ client: scope.client, signal, query: { source: 'Web', limit: recentLimit } })),
        signal,
      ),
  });

/** One page of the thread list for a source and title filter, at a cursor. */
export const listQuery = (scope: SecurityScope, source: ThreadSource | undefined, q: string | undefined, cursor: string | undefined) =>
  queryOptions({
    queryKey: [...conversationKeys.lists(scope), 'page', sourceFilter(source), q ?? '', cursor ?? ''] as const,
    queryFn: ({ signal }) =>
      scope.run(
        (signal) =>
          responseData(browserConversations({ client: scope.client, signal, query: { source: sourceFilter(source), q, cursor } })),
        signal,
      ),
  });

/** A thread read backwards: the first page holds the latest messages and each next page the ones before it. */
export const threadQuery = (scope: SecurityScope, conversationId: string) =>
  infiniteQueryOptions({
    queryKey: conversationKeys.thread(scope, conversationId),
    initialPageParam: undefined as number | undefined,
    queryFn: ({ signal, pageParam }) =>
      scope.run(
        (signal) =>
          responseData(
            browserConversation({
              client: scope.client,
              signal,
              path: { conversationId },
              query: { before: pageParam, limit: threadPageSize },
            }),
          ),
        signal,
      ),
    getNextPageParam: (page) => (page.earlierBeforeOrdinal == null ? undefined : Number(page.earlierBeforeOrdinal)),
  });

/** The repositories whose code the caller can read and whose name contains the text: sources and context references of a conversation. */
export const repositoriesQuery = (scope: SecurityScope, q: string) =>
  queryOptions({
    queryKey: conversationKeys.repositories(scope, q),
    queryFn: ({ signal }) =>
      scope.run(
        (signal) =>
          responseData(
            browserRepositoryDirectory({ client: scope.client, signal, query: { q: q || undefined, access: 'Code', limit: 20 } }),
          ),
        signal,
      ),
  });

export const startRun = (scope: SecurityScope, body: BrowserAgentRunStart) =>
  scope.run((signal) => responseData(browserStartAgentRun({ client: scope.client, signal, headers: scope.headers, body })));

export const retryRun = (scope: SecurityScope, runId: string, profileId: string) =>
  scope.run((signal) =>
    responseData(browserRetryAgentRun({ client: scope.client, signal, headers: scope.headers, path: { runId }, body: { profileId } })),
  );

export const cancelRun = (scope: SecurityScope, runId: string) =>
  scope.run((signal) => responseData(browserCancelAgentRun({ client: scope.client, signal, headers: scope.headers, path: { runId } })));

export const renameConversation = (scope: SecurityScope, conversationId: string, title: string, expectedRevision: string) =>
  scope.run((signal) =>
    responseData(
      browserRenameConversation({
        client: scope.client,
        signal,
        headers: scope.headers,
        path: { conversationId },
        body: { title, expectedRevision },
      }),
    ),
  );

export const deleteConversation = (scope: SecurityScope, conversationId: string) =>
  scope.run((signal) =>
    responseData(browserDeleteConversation({ client: scope.client, signal, headers: scope.headers, path: { conversationId } })),
  );

/** The thread's files, each with every version, newest first. */
export const filesQuery = (scope: SecurityScope, conversationId: string) =>
  queryOptions({
    queryKey: conversationKeys.files(scope, conversationId),
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserConversationFiles({ client: scope.client, signal, path: { conversationId } })), signal),
  });

/** The address that downloads a version of a thread's file. */
export const fileContentHref = (conversationId: string, path: string, version: number) =>
  `/web-api/ai/conversations/${conversationId}/files/content?${new URLSearchParams({ path, version: String(version) })}`;

/** A version's text; versions never change, so it is read once. */
export const fileTextQuery = (scope: SecurityScope, conversationId: string, path: string, version: number) =>
  queryOptions({
    queryKey: [...conversationKeys.files(scope, conversationId), 'text', path, version] as const,
    staleTime: Infinity,
    queryFn: ({ signal }) =>
      scope.run(
        (signal) =>
          responseData(
            browserConversationFileContent({
              client: scope.client,
              signal,
              path: { conversationId },
              query: { path, version },
              parseAs: 'text',
            }),
          ) as Promise<unknown> as Promise<string>,
        signal,
      ),
  });
