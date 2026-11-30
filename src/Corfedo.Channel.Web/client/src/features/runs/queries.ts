import { queryOptions } from '@tanstack/react-query';
import {
  browserAgentRuns,
  browserAgentRunTrace,
  browserAgentTraceLevels,
  browserAgentTraceNode,
  browserCancelWorkspaceAgentRun,
} from '../../api/generated';
import { responseData } from '../../api/http';
import type { SecurityScope } from '../../app/security';
import { runsQuery, traceScope, type RunList, type RunsSearch } from './url';

export const runKeys = {
  all: (scope: SecurityScope) => [...scope.key, 'runs'] as const,
  levels: (scope: SecurityScope) => [...runKeys.all(scope), 'levels'] as const,
  list: (scope: SecurityScope, list: RunList, search: RunsSearch) => [...runKeys.all(scope), 'list', list, search] as const,
  trace: (scope: SecurityScope, list: RunList, runId: string) => [...runKeys.all(scope), 'trace', list, runId] as const,
  node: (scope: SecurityScope, list: RunList, runId: string, node: string, status: string) =>
    [...runKeys.all(scope), 'node', list, runId, node, status] as const,
};

/** The viewer's trace levels on their own runs and on every run, and the AI traces setting when the viewer may change it. */
export const traceLevelsQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: runKeys.levels(scope),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserAgentTraceLevels({ client: scope.client, signal })), signal),
  });

/** One page of a run list for its URL state. */
export const runListQuery = (scope: SecurityScope, list: RunList, search: RunsSearch) =>
  queryOptions({
    queryKey: runKeys.list(scope, list, search),
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserAgentRuns({ client: scope.client, signal, query: runsQuery(list, search) })), signal),
  });

/** A run's node tree, found in the list's scope. */
export const traceQuery = (scope: SecurityScope, list: RunList, runId: string) =>
  queryOptions({
    queryKey: runKeys.trace(scope, list, runId),
    queryFn: ({ signal }) =>
      scope.run(
        (signal) =>
          responseData(browserAgentRunTrace({ client: scope.client, signal, path: { runId }, query: { scope: traceScope(list) } })),
        signal,
      ),
  });

/** One node's content at the viewer's levels; the node's status is part of the key, so a node that changes during a live run is read again. */
export const nodeQuery = (scope: SecurityScope, list: RunList, runId: string, node: string, status: string) =>
  queryOptions({
    queryKey: runKeys.node(scope, list, runId, node, status),
    queryFn: ({ signal }) =>
      scope.run(
        (signal) =>
          responseData(
            browserAgentTraceNode({ client: scope.client, signal, path: { runId }, query: { id: node, scope: traceScope(list) } }),
          ),
        signal,
      ),
  });

/** Ends an unfinished run of the workspace at once, for holders of AI management; the outcome is `cancelled` or `already_ended`. */
export const cancelRun = (scope: SecurityScope, runId: string) =>
  scope.run((signal) =>
    responseData(browserCancelWorkspaceAgentRun({ client: scope.client, signal, headers: scope.headers, path: { runId } })),
  );
