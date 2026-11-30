import { queryOptions } from '@tanstack/react-query';
import {
  browserCriticalFindingCount,
  browserDismissSecurityFinding,
  browserPackageCompletions,
  browserPackageDirectory,
  browserPackageUsage,
  browserPackageUses,
  browserReopenSecurityFinding,
  browserRepositoryChoices,
  browserSecurityAdvisories,
  browserSecurityAdvisory,
  browserSecurityAdvisoryCompletions,
  browserSecurityFinding,
  browserSecurityFindings,
  browserSecurityOverview,
  browserSecurityOverviewCoverage,
  browserSecurityTrend,
  type BrowserSecurityTrendRange,
  browserSecurityPackageFindings,
  type BrowserDismissalReason,
  type BrowserFindingSort,
  type BrowserFindingState,
  type BrowserPackageOrigin,
  type BrowserSecurityClassification,
  type BrowserSecuritySeverity,
  type BrowserDependencyEcosystem,
} from '../../../api/generated';
import { BrowserError, responseData } from '../../../api/http';
import type { SecurityScope } from '../../../app/security';
import type { FilterCompletion } from '../../../components/corfedo/FilterBar';
import { advisoryChoice, packageChoice, type FindingKey, type PackageKey } from '../model';

export const securityKeys = {
  all: (scope: SecurityScope) => [...scope.key, 'security'] as const,
  overview: (scope: SecurityScope) => [...securityKeys.all(scope), 'overview'] as const,
  coverage: (scope: SecurityScope) => [...securityKeys.all(scope), 'coverage'] as const,
  trend: (scope: SecurityScope, range: BrowserSecurityTrendRange) => [...securityKeys.all(scope), 'trend', range] as const,
  criticalCount: (scope: SecurityScope) => [...securityKeys.all(scope), 'critical-count'] as const,
  findings: (scope: SecurityScope, filter: FindingQuery) => [...securityKeys.all(scope), 'findings', filter] as const,
  finding: (scope: SecurityScope, key: FindingKey) => [...securityKeys.all(scope), 'finding', key.repositoryId, key.findingId] as const,
  advisories: (scope: SecurityScope, filter: AdvisoryQuery) => [...securityKeys.all(scope), 'advisories', filter] as const,
  advisory: (scope: SecurityScope, advisoryId: string) => [...securityKeys.all(scope), 'advisory', advisoryId] as const,
  packageFindings: (scope: SecurityScope, key: PackageKey) =>
    [...securityKeys.all(scope), 'package-findings', key.ecosystem, key.name] as const,
  usage: (scope: SecurityScope, key: PackageKey) => [...securityKeys.all(scope), 'usage', key.ecosystem, key.name] as const,
  uses: (scope: SecurityScope, query: UsesQuery) => [...securityKeys.all(scope), 'uses', query] as const,
  packages: (scope: SecurityScope, filter: PackagesQuery) => [...securityKeys.all(scope), 'packages', filter] as const,
};

/** The page is forbidden for the actor: the operation's repository permission is missing on every repository. */
export const forbidden = (error: unknown) => error instanceof BrowserError && error.status === 403 && error.code === 'permission_denied';
/** A stale revision, a state that does not allow the action, or changed authority. */
export const conflict = (error: unknown) => error instanceof BrowserError && error.status === 409;

// While the workspace's figures are being prepared, the overview and the critical count are read again at this interval.
const preparingRefresh = 30_000;

export const overviewQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: securityKeys.overview(scope),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserSecurityOverview({ client: scope.client, signal })), signal),
    refetchInterval: (query) => (query.state.data?.preparing ? preparingRefresh : false),
  });

/** The overview's coverage states and advisory freshness, for pages that state coverage without the overview. */
export const coverageQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: securityKeys.coverage(scope),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserSecurityOverviewCoverage({ client: scope.client, signal })), signal),
  });

/** Open, new and resolved findings per UTC week over the range, from finding state transitions. */
export const trendQuery = (scope: SecurityScope, range: BrowserSecurityTrendRange) =>
  queryOptions({
    queryKey: securityKeys.trend(scope, range),
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserSecurityTrend({ client: scope.client, signal, query: { range } })), signal),
  });

/** Open critical findings over the repositories where the actor has security read. */
export const criticalCountQuery = (scope: SecurityScope) =>
  queryOptions({
    queryKey: securityKeys.criticalCount(scope),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserCriticalFindingCount({ client: scope.client, signal })), signal),
    refetchInterval: (query) => (query.state.data?.preparing ? preparingRefresh : false),
  });

export type FindingQuery = {
  q?: string;
  state?: BrowserFindingState[];
  severity?: BrowserSecuritySeverity[];
  classification?: BrowserSecurityClassification[];
  repositoryId?: string;
  ecosystem?: BrowserDependencyEcosystem;
  package?: string;
  version?: string;
  upgrade?: string;
  advisory?: string;
  sort?: BrowserFindingSort;
  cursor?: string;
  limit?: number;
};
export const findingsQuery = (scope: SecurityScope, filter: FindingQuery) =>
  queryOptions({
    queryKey: securityKeys.findings(scope, filter),
    queryFn: ({ signal }) =>
      scope.run(
        (signal) => responseData(browserSecurityFindings({ client: scope.client, signal, query: { limit: 50, ...filter } })),
        signal,
      ),
  });

export const findingQuery = (scope: SecurityScope, key: FindingKey) =>
  queryOptions({
    queryKey: securityKeys.finding(scope, key),
    queryFn: ({ signal }) =>
      scope.run(
        (signal) =>
          responseData(
            browserSecurityFinding({ client: scope.client, signal, path: { repositoryId: key.repositoryId, findingId: key.findingId } }),
          ),
        signal,
      ),
  });

export type AdvisoryQuery = {
  q?: string;
  severity?: BrowserSecuritySeverity[];
  affected?: boolean;
  ecosystem?: BrowserDependencyEcosystem;
  package?: string;
  cursor?: string;
  limit?: number;
};
export const advisoriesQuery = (scope: SecurityScope, filter: AdvisoryQuery) =>
  queryOptions({
    queryKey: securityKeys.advisories(scope, filter),
    queryFn: ({ signal }) =>
      scope.run(
        (signal) => responseData(browserSecurityAdvisories({ client: scope.client, signal, query: { limit: 50, ...filter } })),
        signal,
      ),
  });

export const advisoryQuery = (scope: SecurityScope, advisoryId: string) =>
  queryOptions({
    queryKey: securityKeys.advisory(scope, advisoryId),
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserSecurityAdvisory({ client: scope.client, signal, path: { advisoryId } })), signal),
  });

export const packageFindingsQuery = (scope: SecurityScope, key: PackageKey) =>
  queryOptions({
    queryKey: securityKeys.packageFindings(scope, key),
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserSecurityPackageFindings({ client: scope.client, signal, query: key })), signal),
  });

export const usageQuery = (scope: SecurityScope, key: PackageKey) =>
  queryOptions({
    queryKey: securityKeys.usage(scope, key),
    queryFn: ({ signal }) => scope.run((signal) => responseData(browserPackageUsage({ client: scope.client, signal, query: key })), signal),
  });

/** One page of the repositories using a package, or one version of it; later pages carry the first page's revision. */
export type UsesQuery = PackageKey & { origin?: BrowserPackageOrigin; text?: string; revision?: string; cursor?: string };
export const packageUsesQuery = (scope: SecurityScope, query: UsesQuery) =>
  queryOptions({
    queryKey: securityKeys.uses(scope, query),
    queryFn: ({ signal }) =>
      scope.run((signal) => responseData(browserPackageUses({ client: scope.client, signal, query: { ...query, limit: 50 } })), signal),
  });

/** One page of the workspace package directory. */
export type PackagesQuery = { q?: string; ecosystem?: BrowserDependencyEcosystem; findings?: boolean; cursor?: string };
export const packagesQuery = (scope: SecurityScope, filter: PackagesQuery) =>
  queryOptions({
    queryKey: securityKeys.packages(scope, filter),
    queryFn: ({ signal }) =>
      scope.run(
        (signal) => responseData(browserPackageDirectory({ client: scope.client, signal, query: { ...filter, limit: 50 } })),
        signal,
      ),
  });

/** Installed or declared packages under the typed prefix, optionally in one ecosystem, for the findings package filter. */
export const packageCompletion = (scope: SecurityScope, ecosystem?: BrowserDependencyEcosystem): FilterCompletion => ({
  key: [...securityKeys.all(scope), 'package-completions', ecosystem ?? null],
  load: (text, signal) =>
    scope
      .run(
        (signal) =>
          responseData(
            browserPackageCompletions({ client: scope.client, signal, query: { purpose: 'Explore', ecosystem, prefix: text, limit: 12 } }),
          ),
        signal,
      )
      .then((page) => page.suggestions.map(packageChoice)),
});
/** Advisories whose ID or alias starts with the typed text, for the findings advisory filter. */
export const advisoryCompletion = (scope: SecurityScope): FilterCompletion => ({
  key: [...securityKeys.all(scope), 'advisory-completions'],
  load: (text, signal) =>
    scope
      .run(
        (signal) =>
          responseData(
            browserSecurityAdvisoryCompletions({ client: scope.client, signal, query: { purpose: 'Explore', prefix: text, limit: 12 } }),
          ),
        signal,
      )
      .then((page) => page.suggestions.map(advisoryChoice)),
});

/** Repositories whose security findings the caller can read and whose name contains the typed text, for the findings repository filter. */
export const repositoryCompletion = (scope: SecurityScope): FilterCompletion => ({
  key: [...securityKeys.all(scope), 'repository-completions'],
  load: (text, signal) =>
    scope
      .run(
        (signal) =>
          responseData(browserRepositoryChoices({ client: scope.client, signal, query: { q: text, access: 'Security', limit: 12 } })),
        signal,
      )
      .then((page) => page.repositories.map((item) => ({ value: item.repositoryId, label: item.name }))),
});

export const dismissFinding = (
  scope: SecurityScope,
  key: FindingKey,
  request: { reason: BrowserDismissalReason; comment?: string; expectedRevision: string },
) =>
  scope.run((signal) =>
    responseData(browserDismissSecurityFinding({ client: scope.client, signal, headers: scope.headers, path: { ...key }, body: request })),
  );

export const reopenFinding = (scope: SecurityScope, key: FindingKey, expectedRevision: string) =>
  scope.run((signal) =>
    responseData(
      browserReopenSecurityFinding({ client: scope.client, signal, headers: scope.headers, path: { ...key }, body: { expectedRevision } }),
    ),
  );

/** Refreshes every security read after a triage change; the scope may have been left meanwhile. */
export function refreshSecurity(scope: SecurityScope) {
  if (!scope.signal.aborted) void scope.queries.invalidateQueries({ queryKey: securityKeys.all(scope) });
}
