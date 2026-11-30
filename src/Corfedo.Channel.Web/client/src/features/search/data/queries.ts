import { queryOptions } from '@tanstack/react-query';
import type { SecurityScope } from '../../../app/security';
import { capture } from '../../../app/analytics';
import type { HistoryEntry, SearchRequest, SearchResponse } from '../model';
import { searchSource } from './source';

export const searchKeys = {
  all: (scope: SecurityScope) => [...scope.key, 'search'] as const,
  history: (scope: SecurityScope) => [...scope.key, 'search', 'history'] as const,
};

/**
 * The analytics event of a submitted search: its text (at most 500 characters), the first page's result count and whether more pages
 * follow, duration and whether it reached the work limit.
 */
function searchEvent(query: string, response: SearchResponse) {
  if (!response.ok) return { query: query.slice(0, 500), failed: response.failure.kind };
  const { page } = response;
  return {
    query: query.slice(0, 500),
    results: page.results.length,
    results_exact: !page.continuation,
    duration_ms: Math.round(page.elapsedMs),
    work_limit: page.execution?.partialReasons.includes('WorkLimit') ?? false,
  };
}

/*
 * A submitted search is not repeated on window focus or remount: results stay as loaded until the user submits again,
 * and a repeated request would record history again. The Gateway records a recorded first page asynchronously, so the cached
 * history list gets the entry at once; the list is replaced by the backend's when it reloads.
 */
export const searchQuery = (scope: SecurityScope, request: SearchRequest) =>
  queryOptions({
    queryKey: [...searchKeys.all(scope), 'code', request.query, request.continuation ?? null, !!request.diagnostics] as const,
    queryFn: async ({ signal }) => {
      const response = await scope.run((signal) => searchSource.search(scope, request, signal), signal);
      if (!request.continuation) capture('search_submitted', searchEvent(request.query, response));
      if (response.ok && request.recordHistory && !request.continuation)
        scope.queries.setQueryData(
          searchKeys.history(scope),
          (entries: HistoryEntry[] | undefined) =>
            entries && [
              { id: `pending:${crypto.randomUUID()}`, query: request.query, submittedAt: new Date().toISOString() },
              ...entries.filter((entry) => entry.query !== request.query),
            ],
        );
      return response;
    },
    staleTime: Infinity,
    refetchOnWindowFocus: false,
  });

/**
 * The tally of a submitted query, loaded beside its first page and kept for its later pages. Like the search, it is not repeated on
 * window focus or remount, and a failed tally is not retried: the page shows the results without counts.
 */
export const tallyQuery = (scope: SecurityScope, query: string) =>
  queryOptions({
    queryKey: [...searchKeys.all(scope), 'tally', query] as const,
    queryFn: ({ signal }) => scope.run((signal) => searchSource.tally(scope, query, signal), signal),
    staleTime: Infinity,
    refetchOnWindowFocus: false,
    retry: false,
  });

/** A file at the published build, or at `commit` when given. */
export const fileQuery = (scope: SecurityScope, repositoryId: string, path: string, commit?: string) =>
  queryOptions({
    queryKey: [...searchKeys.all(scope), 'file', repositoryId, path, commit ?? null] as const,
    queryFn: ({ signal }) => scope.run((signal) => searchSource.readFile(scope, repositoryId, path, commit, signal), signal),
  });

export const historyQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: searchKeys.history(scope),
    queryFn: ({ signal }) => scope.run((signal) => searchSource.history(scope, signal), signal),
  });
