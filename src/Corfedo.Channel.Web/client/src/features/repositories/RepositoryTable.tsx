import { useEffect, useState, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import {
  ArchiveIcon,
  CircleDotIcon,
  CirclePauseIcon,
  EyeIcon,
  GitForkIcon,
  PlugIcon,
  RefreshCwIcon,
  RotateCcwIcon,
  SearchXIcon,
} from 'lucide-react';
import type { BrowserRepositoryDirectoryEntry } from '../../api/generated';
import { BrowserError } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { FilterBar, SortMenu, type ActiveFilter, type FilterDefinition } from '../../components/corfedo/FilterBar';
import { DataTable, TableSkeleton, type Column } from '../../components/corfedo/DataTable';
import { Pager, useCursorTrail } from '../../components/corfedo/Pager';
import { ago, formatDate, formatDateTime } from '../../lib/time';
import { Button } from '@/components/ui/button';
import { cn } from '@/lib/utils';
import { tenantQuery } from '../access/queries';
import { QueryState } from '../security/parts';
import { connectionsQuery } from '../sources/queries';
import { directoryQuery } from './data/queries';
import {
  buildLabels,
  buildOfToken,
  buildStates,
  inProgress,
  providerName,
  repositoryPath,
  shortCommit,
  statusLabels,
  statusOfToken,
  statuses,
  tokenOfBuild,
  tokenOfStatus,
  type BuildToken,
  type StatusToken,
} from './model';
import { Badge } from '@/components/ui/badge';
import { ForgeIcon, StatusBadge } from './parts';
import type { DirectorySearch, FlagToken, IndexingToken, VisibilityToken } from './search';

// Statuses refresh at this interval while any listed repository has a build preparing.
const refreshInterval = 30_000;
// The directory's default page size, which the listing does not override.
const pageSize = 50;

type Props = {
  /** The listing's search, filters and page, kept in the page's URL. */
  search: DirectorySearch;
  onSearch: (next: DirectorySearch, replace?: boolean) => void;
  /** The repository's name as the row's `RowLink`, or the name alone for a row that opens nothing. */
  link: (row: BrowserRepositoryDirectoryEntry, name: ReactNode) => ReactNode;
  /** Why a row opens nothing on this page. */
  disabled?: (row: BrowserRepositoryDirectoryEntry) => string | undefined;
  /** A source connection the page fixes: its repositories only, without the source filter. */
  source?: string;
  /** Columns after the standard ones. */
  columns?: Column<BrowserRepositoryDirectoryEntry>[];
  /** Offers the filter by the state of a current build that is not the published one, for pages that manage indexing. */
  builds?: boolean;
};

/**
 * The repositories the actor can see, by canonical name or last indexed build, with whether they are searchable, their indexed commit and their
 * forge's archived and fork flags: searchable, filtered by status, source, the forge's flags and, with `builds`, build state, and paged. Repositories no longer found on their forge are listed only under their own filter. Pages
 * choose where a row leads.
 */
export function RepositoryTable({ search, onSearch, link, disabled, source, columns: extra = [], builds }: Props) {
  const scope = useSecurityScope();
  const permissions = useQuery(tenantQuery(scope)).data?.permissions ?? [];
  const connections = useQuery({ ...connectionsQuery(scope), enabled: permissions.includes('SourcesRead') && !source });
  const filter = {
    q: search.q?.trim() || undefined,
    source: source ?? search.source,
    status: search.status && statusOfToken(search.status),
    build: builds && search.build ? buildOfToken(search.build) : undefined,
    archived: flag(search.archived),
    fork: flag(search.fork),
    public: search.visibility ? search.visibility === 'public' : undefined,
    indexing: search.indexing ? search.indexing === 'on' : undefined,
    sort: search.sort === 'indexed' ? ('LastPublished' as const) : search.sort === 'committed' ? ('LastCommit' as const) : undefined,
    gone: search.gone ? true : undefined,
  };
  const result = useQuery({
    ...directoryQuery(scope, { ...filter, cursor: search.cursor }),
    placeholderData: (previous) => previous,
    refetchInterval: (query) => (query.state.data?.repositories.some(inProgress) ? refreshInterval : false),
  });
  const pager = useCursorTrail(search.cursor, filter, (cursor) => onSearch({ cursor }));

  // A cursor the server no longer accepts (the listing changed or the link is old) restarts from the first page.
  const [restarted, setRestarted] = useState(false);
  const rejected = result.isError && search.cursor !== undefined && result.error instanceof BrowserError && result.error.status === 400;
  useEffect(() => {
    if (rejected) {
      setRestarted(true);
      onSearch({ cursor: undefined }, true);
    }
  }, [rejected]);

  const definitions: FilterDefinition[] = [
    {
      key: 'status',
      label: 'Status',
      icon: <CircleDotIcon />,
      options: statuses.map((status) => ({ value: tokenOfStatus(status), label: statusLabels[status] })),
    },
    ...(builds
      ? [
          {
            key: 'build',
            label: 'Indexing',
            icon: <RefreshCwIcon />,
            options: buildStates.map((state) => ({ value: tokenOfBuild(state), label: buildLabels[state] })),
          },
        ]
      : []),
    ...(connections.data?.length
      ? [
          {
            key: 'source',
            label: 'Source',
            icon: <PlugIcon />,
            options: connections.data.map((connection) => ({ value: connection.forgeConnectionId, label: connection.name })),
          },
        ]
      : []),
    {
      key: 'indexing',
      label: 'Indexing switch',
      icon: <CirclePauseIcon />,
      options: [
        { value: 'on', label: 'On' },
        { value: 'off', label: 'Off' },
      ],
    },
    {
      key: 'visibility',
      label: 'Visibility',
      icon: <EyeIcon />,
      options: [
        { value: 'public', label: 'Public' },
        { value: 'private', label: 'Private' },
      ],
    },
    { key: 'archived', label: 'Archived', icon: <ArchiveIcon />, options: flagOptions },
    { key: 'fork', label: 'Fork', icon: <GitForkIcon />, options: flagOptions },
    { key: 'gone', label: 'Forge', icon: <SearchXIcon />, options: [{ value: 'gone', label: 'Not found on forge' }] },
  ];
  const filters: ActiveFilter[] = [
    ...(search.status ? [{ key: 'status', value: search.status }] : []),
    ...(builds && search.build ? [{ key: 'build', value: search.build }] : []),
    ...(search.source && !source ? [{ key: 'source', value: search.source }] : []),
    ...(search.indexing ? [{ key: 'indexing', value: search.indexing }] : []),
    ...(search.visibility ? [{ key: 'visibility', value: search.visibility }] : []),
    ...(search.archived ? [{ key: 'archived', value: search.archived }] : []),
    ...(search.fork ? [{ key: 'fork', value: search.fork }] : []),
    ...(search.gone ? [{ key: 'gone', value: 'gone' }] : []),
  ];
  const filtered =
    filter.q !== undefined ||
    (filter.source !== undefined && !source) ||
    filter.status !== undefined ||
    filter.build !== undefined ||
    filter.archived !== undefined ||
    filter.fork !== undefined ||
    filter.public !== undefined ||
    filter.indexing !== undefined ||
    filter.gone !== undefined;
  const rows = result.data?.repositories;
  const columns: Column<BrowserRepositoryDirectoryEntry>[] = [
    {
      header: 'Repository',
      primary: true,
      cell: (row) => (
        <span className="flex min-w-0 items-center gap-2">
          <ForgeIcon provider={row.provider} className={cn('size-4', disabled?.(row) && 'text-muted-foreground')} />
          {link(row, <span className="truncate font-mono text-code">{repositoryPath(row)}</span>)}
          <span className="shrink-0 text-xs text-muted-foreground">{row.forgeHost}</span>
          {row.archived && (
            <Badge variant="outline" className="shrink-0">
              Archived
            </Badge>
          )}
          {row.fork && (
            <Badge variant="outline" className="shrink-0">
              Fork
            </Badge>
          )}
          {row.goneSince && (
            <Badge variant="outline" className="shrink-0" title={`Not found since ${formatDate(row.goneSince)}`}>
              Not found on {providerName(row.provider) ?? 'forge'}
            </Badge>
          )}
        </span>
      ),
    },
    // Set widths keep the columns in place from page to page; the repository name takes the rest.
    {
      header: 'Status',
      width: '10rem',
      cell: (row) => <StatusBadge status={row.status} build={row.build} indexingEnabled={row.indexingEnabled} />,
    },
    { header: 'Indexed commit', width: '11rem', cell: (row) => <Published row={row} /> },
    { header: 'Last commit', width: '12.5rem', cell: (row) => <LastCommit row={row} /> },
    ...extra,
  ];
  if (rows?.length === 0 && !filtered && !search.cursor)
    return source ? (
      <p className="text-muted-foreground">
        No repositories linked yet. Add a rule and run discovery to link repositories from this source.
      </p>
    ) : (
      <EmptyDirectory canConnect={permissions.includes('SourcesWrite')} />
    );
  return (
    <>
      {restarted && (
        <p role="status" className="mb-3 flex items-center gap-2 text-muted-foreground">
          <RotateCcwIcon className="size-4 shrink-0" aria-hidden="true" />
          Results changed since this page was loaded. Showing the first page.
        </p>
      )}
      <DataTable
        caption="Repositories"
        columns={columns}
        rows={rows}
        rowKey={(row) => row.repositoryId}
        disabled={disabled}
        pending={<QueryState query={result} loading="Loading repositories…" skeleton={<TableSkeleton columns={columns} />} />}
        empty={
          <>
            No repositories match this search.{' '}
            <button
              type="button"
              className="font-medium link"
              onClick={() =>
                onSearch({
                  q: undefined,
                  source: undefined,
                  status: undefined,
                  build: undefined,
                  archived: undefined,
                  fork: undefined,
                  visibility: undefined,
                  indexing: undefined,
                  gone: undefined,
                  cursor: undefined,
                })
              }
            >
              Clear filters
            </button>
          </>
        }
        toolbar={
          <div className="flex items-start gap-2">
            <FilterBar
              label="Search repositories"
              definitions={definitions}
              filters={filters}
              placeholder={source ? 'Filter by name or status' : 'Filter by name, status or source'}
              onFiltersChange={(next) => {
                setRestarted(false);
                onSearch({
                  status: next.findLast((item) => item.key === 'status')?.value as StatusToken | undefined,
                  build: next.findLast((item) => item.key === 'build')?.value as BuildToken | undefined,
                  source: next.findLast((item) => item.key === 'source')?.value,
                  archived: next.findLast((item) => item.key === 'archived')?.value as FlagToken | undefined,
                  fork: next.findLast((item) => item.key === 'fork')?.value as FlagToken | undefined,
                  visibility: next.findLast((item) => item.key === 'visibility')?.value as VisibilityToken | undefined,
                  indexing: next.findLast((item) => item.key === 'indexing')?.value as IndexingToken | undefined,
                  gone: next.some((item) => item.key === 'gone') ? 'true' : undefined,
                  cursor: undefined,
                });
              }}
              text={search.q}
              onText={(q) => {
                setRestarted(false);
                onSearch({ q, cursor: undefined });
              }}
            />
            <SortMenu
              value={search.sort ?? 'name'}
              onChange={(sort) => {
                setRestarted(false);
                onSearch({ sort: sort === 'name' ? undefined : sort, cursor: undefined }, true);
              }}
              options={[
                { value: 'name', label: 'Name' },
                { value: 'indexed', label: 'Last indexed' },
                { value: 'committed', label: 'Last commit' },
              ]}
            />
          </div>
        }
        footer={
          rows && (
            <Pager
              next={result.data?.nextCursor ? () => pager.next(result.data!.nextCursor!) : undefined}
              previous={pager.previous}
              first={pager.first}
              count={{ offset: pager.offset(pageSize), rows: rows.length, total: Number(result.data!.total), capped: false }}
            />
          )
        }
      />
    </>
  );
}

// A forge-flag filter: Yes keeps the flagged repositories, No the others.
const flagOptions = [
  { value: 'only', label: 'Yes' },
  { value: 'no', label: 'No' },
];
const flag = (token: FlagToken | undefined) => (token ? token === 'only' : undefined);

function EmptyDirectory({ canConnect }: { canConnect: boolean }) {
  return (
    <div className="grid justify-items-start gap-3 py-6">
      <p className="text-muted-foreground">No repositories yet. Repositories appear here once a source connection discovers them.</p>
      {canConnect ? (
        <Button asChild>
          <Link to="/settings/sources/new">
            <PlugIcon />
            Connect a source
          </Link>
        </Button>
      ) : (
        <p className="text-muted-foreground">Ask a workspace administrator to connect a source.</p>
      )}
    </div>
  );
}

const none = (
  <span className="text-muted-foreground">
    <span aria-hidden="true">—</span>
    <span className="sr-only">None</span>
  </span>
);

function Published({ row }: { row: BrowserRepositoryDirectoryEntry }) {
  if (!row.publishedCommit || !row.publishedAt) return none;
  return (
    <span className="inline-flex items-baseline gap-1.5">
      <span className="font-mono text-code">{shortCommit(row.publishedCommit)}</span>
      <time dateTime={row.publishedAt} title={formatDateTime(row.publishedAt)} className="text-muted-foreground tabular">
        {ago(row.publishedAt)}
      </time>
    </span>
  );
}

function LastCommit({ row }: { row: BrowserRepositoryDirectoryEntry }) {
  if (!row.publishedCommitDate) return none;
  return (
    <time dateTime={row.publishedCommitDate} className="tabular">
      {formatDateTime(row.publishedCommitDate)}
    </time>
  );
}
