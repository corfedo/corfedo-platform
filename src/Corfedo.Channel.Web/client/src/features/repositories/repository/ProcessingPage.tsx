import { useQuery } from '@tanstack/react-query';
import { useNavigate, useSearch } from '@tanstack/react-router';
import type { BrowserIndexBuildEntry } from '../../../api/generated';
import { useSecurityScope } from '../../../app/context';
import { Section } from '../../../components/Primitives';
import { DataTable, TableSkeleton, type Column } from '../../../components/corfedo/DataTable';
import { Pager, useCursorTrail } from '../../../components/corfedo/Pager';
import { ago, formatDateTime } from '../../../lib/time';
import { Badge } from '@/components/ui/badge';
import { QueryState } from '../../security/parts';
import { buildsQuery } from '../data/queries';
import { fileSize, isCommitRef, refName, shortCommit } from '../model';
import type { ProcessingSearch } from '../search';
import { buildDuration, buildOrigin, buildState, failureLabels } from './builds';
import { useRepository } from './context';

/**
 * The Processing tab: the repository's builds, newest first,
 * with who or what asked for each, its commit and ref, how long it ran, its index size and state. A failed build names the reason;
 * callers with the repository's administration read also see the indexer's diagnostics.
 */
export function ProcessingPage() {
  const scope = useSecurityScope();
  const repository = useRepository();
  // The tab is shown on the shared repository page and on the details page under Settings.
  const search = useSearch({ strict: false }) as ProcessingSearch;
  const navigate = useNavigate();
  const result = useQuery({ ...buildsQuery(scope, repository.repositoryId, search.cursor), placeholderData: (previous) => previous });
  const pager = useCursorTrail(search.cursor, repository.repositoryId, (cursor) => navigate({ to: '.', search: { cursor } }));
  const next = result.data?.nextCursor;
  return (
    <Section title="Indexing history" description="Each request to index this repository, newest first.">
      <DataTable
        caption={`Indexing history of ${repository.name}`}
        rows={result.data?.builds}
        rowKey={(build) => build.buildId}
        align="top"
        pending={
          <QueryState query={result} loading="Loading indexing history…" skeleton={<TableSkeleton columns={buildColumns} align="top" />} />
        }
        empty="Nothing has been indexed yet."
        columns={buildColumns}
        footer={result.data && <Pager next={next ? () => pager.next(next) : undefined} previous={pager.previous} first={pager.first} />}
      />
    </Section>
  );
}

/** The columns of a build table: state with failure and diagnostics, commit, ref, origin, request time, duration and index size. */
export const buildColumns: Column<BrowserIndexBuildEntry>[] = [
  { header: 'State', primary: true, wrap: true, cell: (build) => <BuildState build={build} /> },
  { header: 'Commit', type: 'mono', cell: (build) => <span title={build.pinnedCommit}>{shortCommit(build.pinnedCommit)}</span> },
  {
    header: 'Ref',
    type: 'mono',
    muted: true,
    maxWidth: 'sm',
    cell: (build) => (isCommitRef(build.refSelector) ? 'Pinned commit' : refName(build.refSelector)),
  },
  { header: 'Origin', wrap: true, cell: buildOrigin },
  {
    header: 'Requested',
    type: 'date',
    cell: (build) => (
      <time dateTime={build.requestedAt} title={formatDateTime(build.requestedAt)}>
        {ago(build.requestedAt)}
      </time>
    ),
  },
  { header: 'Duration', type: 'number', cell: (build) => buildDuration(build) ?? '—' },
  { header: 'Index size', type: 'number', cell: (build) => (build.artifactBytes != null ? fileSize(Number(build.artifactBytes)) : '—') },
];

function BuildState({ build }: { build: BrowserIndexBuildEntry }) {
  const state = buildState(build);
  const attempts = Number(build.attempts);
  return (
    <div className="grid gap-1">
      <span className="flex flex-wrap items-center gap-2">
        <Badge variant={state.variant}>{state.label}</Badge>
        {attempts > 1 && <span className="text-xs text-muted-foreground">{attempts} attempts</span>}
      </span>
      {build.failure && <span className="text-danger">{failureLabels[build.failure]}</span>}
      {build.diagnostics.length > 0 && (
        <details className="text-sm">
          <summary className="cursor-pointer text-muted-foreground hover:text-foreground">Diagnostics ({build.diagnostics.length})</summary>
          <ul className="mt-1.5 grid gap-1">
            {build.diagnostics.map((item, index) => (
              <li key={index} className="grid">
                <span>{item.message}</span>
                <span className="font-mono text-code text-muted-foreground">
                  {item.path ? `${item.path} · ` : ''}
                  {item.code}
                </span>
              </li>
            ))}
          </ul>
        </details>
      )}
    </div>
  );
}
