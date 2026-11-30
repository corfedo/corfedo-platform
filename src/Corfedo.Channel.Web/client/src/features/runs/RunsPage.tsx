import { useEffect, useMemo, useState } from 'react';
import { keepPreviousData, useQuery } from '@tanstack/react-query';
import { Link, useNavigate, useSearch } from '@tanstack/react-router';
import { PlusIcon, RotateCcwIcon } from 'lucide-react';
import type { BrowserRunSummary } from '../../api/generated';
import { BrowserError } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { PageTitle } from '../../components/Primitives';
import { DataTable, RowLink, TableSkeleton, type Column } from '../../components/corfedo/DataTable';
import { FilterBar, type ActiveFilter, type FilterDefinition } from '../../components/corfedo/FilterBar';
import { Pager, useCursorTrail } from '../../components/corfedo/Pager';
import { formatDateTime } from '../../lib/time';
import { offered, useWriteAction } from '../../app/writeAction';
import { findPeople } from '../access/queries';
import { QueryState } from '../security/parts';
import { CancelRun } from './CancelRun';
import { count, formatCost, formatDuration, formatStarted, hasLevel, isTerminal, originLabels, runName, spanMs } from './model';
import { AdministratorNote, NoRunAccess, revealsContent, StatusBadge } from './parts';
import { profilesQuery } from '../conversations/data/queries';
import { runListQuery, traceLevelsQuery } from './queries';
import { origins as originValues, outcomes, type RunList, type RunOrigin, type RunsSearch } from './url';
import { useNow } from './useNow';
import { Button } from '@/components/ui/button';

const outcomeLabels: Record<(typeof outcomes)[number], string> = {
  running: 'Running',
  completed: 'Completed',
  limited: 'Limited',
  failed: 'Failed',
  cancelled: 'Cancelled',
};
const browserOrigin = { browser: 'Browser', api: 'Api', mcp: 'Mcp', ai: 'Ai', integration: 'Integration' } as const;
const filterKeys = ['actor', 'origin', 'outcome', 'profile', 'from', 'to'] as const;
type FilterKey = (typeof filterKeys)[number];

/** A local calendar day as `YYYY-MM-DD`, `days` before today. */
const daysAgo = (days: number) => {
  const date = new Date();
  date.setDate(date.getDate() - days);
  return `${date.getFullYear()}-${String(date.getMonth() + 1).padStart(2, '0')}-${String(date.getDate()).padStart(2, '0')}`;
};

// The list a trace was last opened from, with its URL state, so the trace's breadcrumb returns to the same filters and page.
let opened: { runId: string; list: RunList; search: RunsSearch } | undefined;
export const openedFrom = (runId: string, list: RunList) => (opened?.runId === runId && opened.list === list ? opened.search : undefined);

/** `/traces`: the actor's own runs. */
export function RunsPage() {
  const search = useSearch({ from: '/workspace/traces' }) as RunsSearch;
  const navigate = useNavigate({ from: '/traces' });
  return (
    <div className="mx-auto w-full max-w-7xl px-6 pt-11 pb-6 max-sm:px-4 max-sm:pt-6">
      <RunTable
        list="mine"
        title="AI traces"
        search={search}
        onSearch={(next, replace = false) => void navigate({ search: (previous) => ({ ...previous, ...next }), replace })}
      />
    </div>
  );
}

/** `/settings/traces`: every run of the workspace, in Settings. */
export function AgentRunsPage() {
  const search = useSearch({ from: '/workspace/settings/traces' }) as RunsSearch;
  const navigate = useNavigate({ from: '/settings/traces' });
  return (
    <div className="mx-auto w-full max-w-7xl px-6 pt-11 pb-6 max-sm:px-4 max-sm:pt-6">
      <RunTable
        list="all"
        title="AI traces"
        search={search}
        onSearch={(next, replace = false) => void navigate({ search: (previous) => ({ ...previous, ...next }), replace })}
      />
    </div>
  );
}

/**
 * A run list newest first, with filters in the URL and cursor paging. The own list adds the title search; the Settings list adds the Person column and
 * filter. The list refreshes on focus; it does not poll.
 */
function RunTable({
  list,
  title,
  search,
  onSearch,
}: {
  list: RunList;
  title: string;
  search: RunsSearch;
  onSearch: (next: RunsSearch, replace?: boolean) => void;
}) {
  const scope = useSecurityScope();
  const all = list === 'all';
  const access = useQuery((all ? traceLevelsQuery : traceLevelsQuery)(scope));
  const levels = all ? access.data?.access.everyRun : access.data?.access.ownRuns;
  const available = hasLevel(levels, 'structure');
  // Titles are searched in the actor's own runs only; the Settings list shows other members' runs without their titles.
  const searchable = !all && hasLevel(levels, 'content'),
    costs = hasLevel(levels, 'costs');
  const request = { ...search, actor: all ? search.actor : undefined, q: searchable ? search.q : undefined };
  const result = useQuery({ ...runListQuery(scope, list, request), enabled: available, placeholderData: keepPreviousData });
  const profiles = useQuery({ ...profilesQuery(scope), enabled: available });
  const filters = { ...request, cursor: undefined };
  const pager = useCursorTrail(search.cursor, filters, (cursor) => {
    setRestarted(false);
    onSearch({ cursor });
  });
  const now = useNow(result.data?.runs.some((run) => !run.completedAt) ? 1_000 : undefined);
  // Holders of AI management cancel unfinished runs from the Settings list.
  const manage = useWriteAction('AiManage');
  const cancellable = all && offered(manage);

  // The origins the workspace has runs for arrive with the first page and stay while later pages are read.
  const [known, setKnown] = useState<RunOrigin[]>();
  const loadedOrigins = result.data && !request.cursor && !result.isPlaceholderData ? result.data.origins : undefined;
  useEffect(() => {
    if (loadedOrigins) setKnown(originValues.filter((value) => loadedOrigins.includes(browserOrigin[value])));
  }, [loadedOrigins]);
  const shownOrigins = known ?? originValues;

  // A cursor the server no longer accepts (an old link) restarts from the first page.
  const [restarted, setRestarted] = useState(false);
  const rejected = result.isError && search.cursor !== undefined && result.error instanceof BrowserError && result.error.status === 400;
  useEffect(() => {
    if (rejected) {
      setRestarted(true);
      onSearch({ cursor: undefined }, true);
    }
  }, [rejected]);

  const rows = result.data?.runs;
  const people = useMemo(() => new Map((rows ?? []).map((row) => [row.actorId, row.actorName ?? 'Unnamed account'])), [rows]);
  const definitions: FilterDefinition[] = [
    ...(all
      ? [
          {
            key: 'actor',
            label: 'Person',
            options: [...people].map(([value, label]) => ({ value, label })),
            complete: {
              key: [...scope.key, 'runs', 'people'],
              load: (text: string, signal: AbortSignal) => findPeople(scope, text, signal),
            },
          },
        ]
      : []),
    { key: 'origin', label: 'Origin', options: shownOrigins.map((value) => ({ value, label: originLabels[browserOrigin[value]] })) },
    { key: 'outcome', label: 'Status', options: outcomes.map((value) => ({ value, label: outcomeLabels[value] })) },
    {
      key: 'profile',
      label: 'Profile',
      options: (profiles.data?.profiles ?? []).map((profile) => ({ value: profile.profileId, label: profile.name })),
    },
    {
      key: 'from',
      label: 'Since',
      options: [
        { value: daysAgo(0), label: 'Today' },
        { value: daysAgo(6), label: 'Last 7 days' },
        { value: daysAgo(29), label: 'Last 30 days' },
      ],
    },
    ...(request.to ? [{ key: 'to', label: 'Until', options: [] }] : []),
  ];
  const active: ActiveFilter[] = filterKeys.flatMap((key) => (request[key] ? [{ key, value: request[key]! }] : []));
  const applyFilters = (next: ActiveFilter[]) => {
    setRestarted(false);
    onSearch({
      ...(Object.fromEntries(filterKeys.map((key) => [key, next.find((item) => item.key === key)?.value])) as Pick<RunsSearch, FilterKey>),
      cursor: undefined,
    });
  };
  const filtered = active.length > 0 || !!request.q;

  const columns: Column<BrowserRunSummary>[] = [
    {
      header: 'Started',
      type: 'date',
      cell: (row) => (
        <time dateTime={row.createdAt} title={formatDateTime(row.createdAt)}>
          {formatStarted(row.createdAt)}
        </time>
      ),
    },
    {
      header: 'Question',
      primary: true,
      maxWidth: 'lg',
      cell: (row) => {
        const name = runName(row);
        return (
          <div className="grid min-w-48 max-md:min-w-0">
            <RowLink
              to={all ? '/settings/traces/$runId' : '/traces/$runId'}
              params={{ runId: row.runId }}
              search={{}}
              className="truncate"
              onClick={() => {
                opened = { runId: row.runId, list, search };
              }}
            >
              {name.question ?? <span className="text-muted-foreground">Conversation</span>}
            </RowLink>
            <span className="truncate text-sm text-muted-foreground">{name.detail}</span>
          </div>
        );
      },
    },
    ...(all ? [{ header: 'Person', maxWidth: 'sm' as const, cell: (row: BrowserRunSummary) => row.actorName ?? 'Unnamed account' }] : []),
    {
      header: 'Origin',
      maxWidth: 'sm',
      cell: (row) => {
        const client = row.clientName && [row.clientName, row.clientVersion].filter(Boolean).join(' ');
        return (
          <div className="grid">
            <span className="truncate max-md:whitespace-normal">{originLabels[row.origin]}</span>
            {client && (
              <span className="truncate text-sm text-muted-foreground max-md:whitespace-normal" title={client}>
                {client}
              </span>
            )}
          </div>
        );
      },
    },
    {
      header: 'Profile',
      maxWidth: 'sm',
      narrow: 'hide',
      cell: (row) => (
        <div className="grid">
          <span className="truncate">{row.profileName ?? 'Profile unavailable'}</span>
          <span className="truncate text-sm text-muted-foreground">{row.model}</span>
        </div>
      ),
    },
    { header: 'Status', cell: (row) => <StatusBadge status={row.status} outcome={row.outcome} /> },
    { header: 'Time', type: 'number', cell: (row) => formatDuration(spanMs(row.createdAt, row.completedAt, now)) },
    {
      header: 'Calls',
      type: 'number',
      narrow: 'hide',
      cell: (row) => (
        <span title={`${count(row.modelCalls)} model calls, ${count(row.toolCalls)} tool calls`}>
          {count(row.modelCalls)} · {count(row.toolCalls)}
        </span>
      ),
    },
    ...(costs ? [{ header: 'Cost', type: 'number' as const, cell: (row: BrowserRunSummary) => formatCost(row.cost) ?? '—' }] : []),
    ...(cancellable
      ? [
          {
            header: 'Actions',
            type: 'actions' as const,
            cell: (row: BrowserRunSummary) =>
              !isTerminal(row.status) && (
                <CancelRun
                  compact
                  runId={row.runId}
                  label={`Cancel the run of ${row.actorName ?? 'an unnamed account'} started ${formatDateTime(row.createdAt)}`}
                />
              ),
          },
        ]
      : []),
  ];

  if (access.isSuccess && !available)
    return (
      <>
        <PageTitle title={title} />
        <NoRunAccess />
      </>
    );
  const newConversation = (
    <Button asChild variant="outline">
      <Link to="/">
        <PlusIcon />
        New conversation
      </Link>
    </Button>
  );
  return (
    <>
      <PageTitle title={title} />
      {all && (
        <AdministratorNote>
          You’re viewing everyone’s traces in this workspace with administrator access.
          {revealsContent(levels) && ' Viewing the content of another member’s trace is recorded in the audit log.'}
        </AdministratorNote>
      )}
      {restarted && (
        <p role="status" className="mb-3 flex items-center gap-2 text-muted-foreground">
          <RotateCcwIcon className="size-4 shrink-0" aria-hidden="true" />
          This link pointed to a page that no longer exists. Showing the first page.
        </p>
      )}
      {rows?.length === 0 && !filtered && !search.cursor ? (
        !all ? (
          <div className="grid justify-items-start gap-3 text-muted-foreground">
            <p>No traces yet. Ask a question to see how the answer is produced.</p>
            {newConversation}
          </div>
        ) : (
          <p className="text-muted-foreground">No traces in this workspace yet.</p>
        )
      ) : (
        <DataTable
          caption={title}
          columns={columns}
          rows={rows}
          rowKey={(row) => row.runId}
          pending={
            <QueryState
              query={access.isPending ? access : result}
              loading="Loading traces…"
              skeleton={<TableSkeleton columns={columns} />}
            />
          }
          empty={
            <>
              No traces match these filters.{' '}
              <button
                type="button"
                className="font-medium link"
                onClick={() => {
                  setRestarted(false);
                  onSearch({
                    actor: undefined,
                    origin: undefined,
                    outcome: undefined,
                    profile: undefined,
                    from: undefined,
                    to: undefined,
                    q: undefined,
                    cursor: undefined,
                  });
                }}
              >
                Clear filters
              </button>
            </>
          }
          toolbar={
            <FilterBar
              label="Filter traces"
              definitions={definitions}
              filters={active}
              onFiltersChange={applyFilters}
              placeholder={searchable ? 'Search conversation titles…' : 'Filter traces'}
              text={request.q}
              onText={
                searchable
                  ? (q) => {
                      setRestarted(false);
                      onSearch({ q, cursor: undefined });
                    }
                  : undefined
              }
            />
          }
          footer={
            rows && (
              <Pager
                next={result.data?.nextCursor ? () => pager.next(result.data!.nextCursor!) : undefined}
                previous={pager.previous}
                first={pager.first}
              />
            )
          }
        />
      )}
    </>
  );
}
