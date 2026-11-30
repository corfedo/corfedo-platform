import type { BrowserBuildFailureReason, BrowserIndexBuildEntry } from '../../../api/generated';

/** Who or what asked for the build. */
export function buildOrigin(build: BrowserIndexBuildEntry) {
  switch (build.origin) {
    case 'Manual':
      return `Requested by ${build.requestedByName ?? 'a member'}`;
    case 'AutomaticFirstBuild':
      return build.ruleName ? `First index by rule ${build.ruleName}` : 'First index by a discovery rule';
    case 'ChangeCheck':
      return build.connectionName ? `New commit found by ${build.connectionName}` : 'New commit found by a change check';
    case 'InputsChanged':
      return 'Settings changed';
  }
}

/** The build's state; an accepted build is Searchable while it serves search. */
export function buildState(build: BrowserIndexBuildEntry): {
  label: string;
  variant: 'success' | 'info' | 'danger' | 'outline' | 'default';
} {
  if (build.published) return { label: 'Searchable', variant: 'success' };
  switch (build.status) {
    case 'Pending':
      return { label: 'Queued', variant: 'info' };
    case 'Running':
      return { label: 'Indexing', variant: 'info' };
    case 'Accepted':
      return { label: 'Indexed', variant: 'default' };
    case 'Failed':
      return { label: 'Failed', variant: 'danger' };
    case 'Superseded':
      return { label: 'Replaced', variant: 'outline' };
    case 'Unneeded':
      return { label: 'Not needed', variant: 'outline' };
  }
}

export const failureLabels: Record<BrowserBuildFailureReason, string> = {
  Fetch: 'The repository could not be fetched',
  Extraction: 'Files could not be read',
  Storage: 'The index could not be stored',
  Cancelled: 'Indexing was cancelled',
  ResourceLimit: 'The repository exceeds the indexer’s limits',
  Internal: 'The indexer failed',
  TimedOut: 'The indexer stopped responding',
  InvalidOutput: 'The index failed validation',
  SourceAccess: 'The source refused access to the repository',
};

/** How long the build ran, from its first assignment to its last attempt's end. */
export function buildDuration(build: Pick<BrowserIndexBuildEntry, 'startedAt' | 'finishedAt'>) {
  if (!build.startedAt || !build.finishedAt) return undefined;
  const seconds = Math.max(0, Math.round((Date.parse(build.finishedAt) - Date.parse(build.startedAt)) / 1000));
  if (seconds < 60) return `${seconds} s`;
  const minutes = Math.floor(seconds / 60);
  if (minutes < 60) return seconds % 60 ? `${minutes} min ${seconds % 60} s` : `${minutes} min`;
  return minutes % 60 ? `${Math.floor(minutes / 60)} h ${minutes % 60} min` : `${Math.floor(minutes / 60)} h`;
}
