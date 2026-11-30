import { queryOptions } from '@tanstack/react-query';
import { browserAuditEvents, browserRecentAuditChanges } from '../../api/generated';
import { responseData } from '../../api/http';
import type { SecurityScope } from '../../app/security';
import { auditQuery, type AuditSearch } from './url';

/*
 * Each read of the first page is audited, so audit reads do not repeat on window focus; the log refreshes when asked.
 */

/** One page of the audit log for its URL state. */
export const auditEventsQuery = (scope: SecurityScope, search: AuditSearch) =>
  queryOptions({
    queryKey: [...scope.key, 'audit', search] as const,
    refetchOnWindowFocus: false,
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserAuditEvents({ client: scope.client, signal, query: auditQuery(search) })), signal),
  });

/** The Settings overview's latest settings changes; a summary of the workspace, not an audited read of the log. */
export const recentChangesQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: [...scope.key, 'audit', 'recent-changes'] as const,
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserRecentAuditChanges({ client: scope.client, signal, query: { limit: 5 } })), signal),
  });
