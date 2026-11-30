import { useEffect, useId, useMemo, useState, type ReactNode } from 'react';
import { keepPreviousData, useQuery } from '@tanstack/react-query';
import { Link, useNavigate, useSearch } from '@tanstack/react-router';
import { CalendarIcon, CheckIcon, ChevronDownIcon, RefreshCwIcon, RotateCcwIcon } from 'lucide-react';
import type { BrowserAuditEvent, BrowserAuditObject } from '../../api/generated';
import { BrowserError } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { PageTitle } from '../../components/Primitives';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Popover, PopoverContent, PopoverTrigger } from '@/components/ui/popover';
import { cellLine, cellLink, DataTable, type Column } from '../../components/corfedo/DataTable';
import { FilterBar, type ActiveFilter, type FilterDefinition } from '../../components/corfedo/FilterBar';
import { Pager, useCursorTrail } from '../../components/corfedo/Pager';
import { SegmentedControl } from '../../components/corfedo/SegmentedControl';
import { formatDate } from '../../lib/time';
import { runScopes } from '../runs/model';
import { traceLevelsQuery } from '../runs/queries';
import { QueryState } from '../security/parts';
import {
  browserName,
  categoryLabels,
  changeRows,
  dayLabel,
  exactTime,
  objectName,
  objectTypeLabels,
  roleLabels,
  sourceLabel,
  through,
  timeOfDay,
} from './model';
import { findPeople, tenantQuery } from '../access/queries';
import { auditEventsQuery } from './queries';
import { sentence } from './sentence';
import { categories, selectedCategories, type AuditSearch } from './url';

/** A local calendar day as `YYYY-MM-DD`, `days` before today. */
const daysAgo = (days: number) => {
  const date = new Date();
  date.setDate(date.getDate() - days);
  return `${date.getFullYear()}-${String(date.getMonth() + 1).padStart(2, '0')}-${String(date.getDate()).padStart(2, '0')}`;
};

/**
 * `/settings/audit`: the workspace's audit log, newest first under a heading for each
 * day, with filters in the URL and cursor paging. Each entry reads as a sentence after its person. It lists changes and access, and
 * Everything adds the automatic indexing steps. Selecting an entry shows its details below it. The list refreshes with Refresh, not on
 * focus, since every read of the first page is audited; it does not poll.
 */
export function AuditLogPage() {
  const scope = useSecurityScope();
  const search = useSearch({ from: '/workspace/settings/audit' }) as AuditSearch;
  const navigate = useNavigate({ from: '/settings/audit' });
  const go = (next: AuditSearch, replace = false) => void navigate({ search: (previous) => ({ ...previous, ...next }), replace });
  const result = useQuery({ ...auditEventsQuery(scope, search), placeholderData: keepPreviousData });
  const pager = useCursorTrail(search.cursor, { ...search, cursor: undefined }, (cursor) => {
    setRestarted(false);
    go({ cursor });
  });
  const [open, setOpen] = useState<string>();

  // A cursor the server no longer accepts (an old link, or one past its 15 minutes) restarts from the first page.
  const [restarted, setRestarted] = useState(false);
  const rejected =
    result.isError && search.cursor !== undefined && result.error instanceof BrowserError && [400, 410].includes(result.error.status);
  useEffect(() => {
    if (rejected) {
      setRestarted(true);
      go({ cursor: undefined }, true);
    }
  }, [rejected]);

  const rows = result.data?.events;
  const people = useMemo(
    () => new Map((rows ?? []).filter((row) => !row.actorIsSystem).map((row) => [row.actorId, row.actorName ?? 'Unnamed account'])),
    [rows],
  );
  const definitions: FilterDefinition[] = [
    {
      key: 'actor',
      label: 'Person',
      options: [...people].map(([value, label]) => ({ value, label })),
      complete: { key: [...scope.key, 'audit', 'people'], load: (text: string, signal: AbortSignal) => findPeople(scope, text, signal) },
    },
    {
      key: 'category',
      label: 'Category',
      multiple: true,
      options: Object.entries(categories).map(([value, category]) => ({ value, label: categoryLabels[category] })),
    },
  ];
  const active: ActiveFilter[] = [
    ...(search.actor ? [{ key: 'actor', value: search.actor }] : []),
    ...selectedCategories(search).map((value) => ({ key: 'category', value })),
  ];
  const applyFilters = (next: ActiveFilter[]) => {
    setRestarted(false);
    const chosen = next.filter((item) => item.key === 'category').map((item) => item.value);
    // Indexing is listed only under Everything, so choosing it as a category switches to that view.
    go({
      actor: next.find((item) => item.key === 'actor')?.value,
      category: chosen.length > 0 ? chosen.join(',') : undefined,
      view: chosen.includes('processing') ? 'all' : search.view,
      cursor: undefined,
    });
  };
  const showView = (view: 'main' | 'all') => {
    setRestarted(false);
    const chosen = selectedCategories(search).filter((value) => view === 'all' || value !== 'processing');
    go({ view: view === 'all' ? 'all' : undefined, category: chosen.length > 0 ? chosen.join(',') : undefined, cursor: undefined });
  };
  const filterBy = (actorId: string) => {
    setRestarted(false);
    go({ actor: actorId, cursor: undefined });
  };

  const columns: Column<BrowserAuditEvent>[] = [
    {
      header: 'Time',
      type: 'date',
      width: '6rem',
      cell: (row) => (
        <time dateTime={row.createdAt} title={exactTime(row.createdAt)}>
          {timeOfDay(row.createdAt)}
        </time>
      ),
    },
    { header: 'Person', width: '13rem', cell: (row) => <Person event={row} /> },
    { header: 'Event', primary: true, cell: (row) => <Summary event={row} /> },
    {
      header: 'Through',
      width: '10rem',
      muted: true,
      narrow: 'hide',
      cell: (row) => (
        <span className={cellLine} title={through(row)}>
          {through(row)}
        </span>
      ),
    },
  ];

  return (
    <>
      <PageTitle title="Audit log" />
      {restarted && (
        <p role="status" className="mb-3 flex items-center gap-2 text-muted-foreground">
          <RotateCcwIcon className="size-4 shrink-0" aria-hidden="true" />
          This link pointed to a page that no longer exists. Showing the first page.
        </p>
      )}
      {rows?.length === 0 && !search.actor && !search.category && !search.from && !search.to && !search.cursor ? (
        <p className="text-muted-foreground">No changes recorded in this workspace yet.</p>
      ) : (
        <DataTable
          caption="Audit log"
          columns={columns}
          rows={rows}
          rowKey={(row) => row.auditEventId}
          group={(row) => dayLabel(row.createdAt)}
          pending={<QueryState query={result} loading="Loading audit log…" />}
          empty={
            <>
              No entries match these filters.{' '}
              <button
                type="button"
                className="font-medium link"
                onClick={() => {
                  setRestarted(false);
                  go({ actor: undefined, category: undefined, from: undefined, to: undefined, cursor: undefined });
                }}
              >
                Clear filters
              </button>
            </>
          }
          onSelect={(row) => setOpen((current) => (current === row.auditEventId ? undefined : row.auditEventId))}
          selected={(row) => row.auditEventId === open}
          after={(row) => row.auditEventId === open && <Details event={row} onFilter={filterBy} />}
          toolbar={
            <div className="flex flex-wrap items-start gap-2">
              <SegmentedControl
                label="Entries"
                value={search.view === 'all' ? 'all' : 'main'}
                onValueChange={showView}
                options={[
                  { value: 'main', label: 'Changes and access' },
                  { value: 'all', label: 'Everything' },
                ]}
              />
              <div className="flex min-w-72 flex-1">
                <FilterBar
                  label="Filter the audit log"
                  definitions={definitions}
                  filters={active}
                  onFiltersChange={applyFilters}
                  placeholder="Filter by person or category"
                />
              </div>
              <DateRange
                from={search.from}
                to={search.to}
                onChange={(from, to) => {
                  setRestarted(false);
                  go({ from, to, cursor: undefined });
                }}
              />
              <Button variant="outline" disabled={result.isFetching} onClick={() => void result.refetch()}>
                <RefreshCwIcon aria-hidden="true" />
                Refresh
              </Button>
            </div>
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

/** Who made the change on one line: the person, the person an agent acted for, or Corfedo itself. */
function Person({ event }: { event: BrowserAuditEvent }) {
  if (event.actorIsSystem) return <span className="text-muted-foreground">Corfedo</span>;
  const name = event.actorName ?? 'Unnamed account';
  return (
    <span className="flex min-w-0 items-center gap-2">
      <span className={cellLine} title={name}>
        {name}
      </span>
      {event.runId && <Badge variant="outline">Agent</Badge>}
    </span>
  );
}

/** The entry's sentence on one line: the objects it names stand out, and the changed value or the reason follows in muted text. */
function Summary({ event }: { event: BrowserAuditEvent }) {
  const { parts, note } = sentence(event);
  const words = parts.map((part) => (typeof part === 'string' ? part : objectName(part)));
  return (
    <span className={cellLine} title={[words.join(' '), note].filter(Boolean).join(' · ')}>
      {parts.map((part, index) => (
        <span key={index}>
          {index > 0 && ' '}
          {typeof part === 'string' ? part : <span className="font-medium">{objectName(part)}</span>}
        </span>
      ))}
      {note && <span className="ml-3 text-muted-foreground">{note}</span>}
    </span>
  );
}

const ranges: { label: string; from?: () => string; to?: () => string }[] = [
  { label: 'Any time' },
  { label: 'Today', from: () => daysAgo(0) },
  { label: 'Yesterday', from: () => daysAgo(1), to: () => daysAgo(1) },
  { label: 'Last 7 days', from: () => daysAgo(6) },
  { label: 'Last 30 days', from: () => daysAgo(29) },
];
const dayText = (day: string) => formatDate(`${day}T00:00:00`).replace(new RegExp(`, ${new Date().getFullYear()}$`), '');

/** The days the log lists: a recent range, or the first and last day of a range of one's own; both ends include their whole day. */
function DateRange({ from, to, onChange }: { from?: string; to?: string; onChange: (from?: string, to?: string) => void }) {
  const [open, setOpen] = useState(false);
  const id = useId();
  const chosen = ranges.find((range) => range.from?.() === from && range.to?.() === to);
  const label =
    chosen?.label ??
    (from && to
      ? from === to
        ? dayText(from)
        : `${dayText(from)} – ${dayText(to)}`
      : from
        ? `Since ${dayText(from)}`
        : `Until ${dayText(to!)}`);
  const today = daysAgo(0);
  return (
    <Popover open={open} onOpenChange={setOpen}>
      <PopoverTrigger asChild>
        <Button variant="outline">
          <CalendarIcon aria-hidden="true" />
          {label}
          <ChevronDownIcon aria-hidden="true" className="text-muted-foreground" />
        </Button>
      </PopoverTrigger>
      <PopoverContent align="end" className="w-64 p-1">
        <ul aria-label="Recent ranges">
          {ranges.map((range) => (
            <li key={range.label}>
              <button
                type="button"
                onClick={() => {
                  onChange(range.from?.(), range.to?.());
                  setOpen(false);
                }}
                className="flex h-8 w-full items-center justify-between rounded-md px-2 text-sm hover:bg-accent focus-visible:-outline-offset-2 pointer-coarse:h-10"
              >
                {range.label}
                {range === chosen && <CheckIcon className="size-4" aria-hidden="true" />}
              </button>
            </li>
          ))}
        </ul>
        <div className="grid grid-cols-[max-content_minmax(0,1fr)] items-center gap-x-3 gap-y-2 px-2 pt-3 pb-2 text-sm">
          <label htmlFor={`${id}-from`} className="text-muted-foreground">
            From
          </label>
          <Input
            id={`${id}-from`}
            type="date"
            value={from ?? ''}
            max={to ?? today}
            onChange={(event) => onChange(event.target.value || undefined, to)}
          />
          <label htmlFor={`${id}-to`} className="text-muted-foreground">
            To
          </label>
          <Input
            id={`${id}-to`}
            type="date"
            value={to ?? ''}
            min={from}
            max={today}
            onChange={(event) => onChange(from, event.target.value || undefined)}
          />
        </div>
      </PopoverContent>
    </Popover>
  );
}

// The permission that opens an object's page; a finding opens for whoever can read its repository.
const pagePermissions: Partial<Record<BrowserAuditObject['type'], string>> = {
  Actor: 'MembersRead',
  Group: 'GroupsRead',
  Repository: 'SourcesRead',
  AiProfile: 'AiManage',
  AiProvider: 'AiManage',
  SignInConnection: 'SignInRead',
  ForgeConnection: 'SourcesRead',
  IntegrationInstallation: 'IntegrationsRead',
};

/**
 * An object of an entry as a link to its page, for the objects that have one and the pages the reader may open; a finding opens within
 * its repository. An object the entry deleted (`plain`) is named without a link.
 */
function ObjectLink({
  object,
  repository,
  permissions,
  plain,
}: {
  object: BrowserAuditObject;
  repository?: BrowserAuditObject;
  permissions: readonly string[];
  plain?: boolean;
}) {
  const name = objectName(object);
  const permission = pagePermissions[object.type];
  if (plain || (permission && !permissions.includes(permission))) return <>{object.type === 'Finding' ? `Finding ${object.key}` : name}</>;
  switch (object.type) {
    case 'Actor':
      return (
        <Link to="/settings/members/$actorId" params={{ actorId: object.key }} className={cellLink}>
          {name}
        </Link>
      );
    case 'Group':
      return (
        <Link to="/settings/groups/$groupId" params={{ groupId: object.key }} className={cellLink}>
          {name}
        </Link>
      );
    case 'Repository':
      return (
        <Link to="/settings/repositories/$repositoryId" params={{ repositoryId: object.key }} className={cellLink}>
          {name}
        </Link>
      );
    case 'AiProfile':
      return (
        <Link to="/settings/ai/profiles/$profileId" params={{ profileId: object.key }} className={cellLink}>
          {name}
        </Link>
      );
    case 'AiProvider':
      return (
        <Link to="/settings/ai/providers/$providerId" params={{ providerId: object.key }} className={cellLink}>
          {name}
        </Link>
      );
    case 'SignInConnection':
      return (
        <Link to="/settings/sign-in/$connectionId" params={{ connectionId: object.key }} className={cellLink}>
          {name}
        </Link>
      );
    case 'ForgeConnection':
      return (
        <Link to="/settings/sources/$connectionId" params={{ connectionId: object.key }} className={cellLink}>
          {name}
        </Link>
      );
    case 'IntegrationInstallation':
      return (
        <Link to="/settings/integrations/$integrationId" params={{ integrationId: object.key }} className={cellLink}>
          {name}
        </Link>
      );
    case 'Finding':
      return repository ? (
        <Link
          to="/security/findings/$repositoryId/$findingId"
          params={{ repositoryId: repository.key, findingId: object.key }}
          className={cellLink}
        >
          Finding {object.key}
        </Link>
      ) : (
        <>Finding {object.key}</>
      );
    case 'Client':
      return object.name !== object.key ? (
        <>
          {name} <span className="font-mono text-code text-muted-foreground">{object.key}</span>
        </>
      ) : (
        <>{name}</>
      );
    default:
      return <>{name}</>;
  }
}

// Actions that delete their target, whose page no longer exists.
const deletions = new Set(['sign_in.connection.removed', 'integration.uninstalled', 'integration.app.removed']);
const deletes = (action: string) => action.endsWith('.deleted') || deletions.has(action);

type Row = [string, ReactNode];

/**
 * An entry's details in two parts: what changed (the changed values and the objects the entry affected, each linked to its page) and how
 * it was made (the person, the exact time, the way in, the app and browser, and the request ID). An agent's run opens under AI traces
 * in Settings.
 */
function Details({ event, onFilter }: { event: BrowserAuditEvent; onFilter: (actorId: string) => void }) {
  const scope = useSecurityScope();
  const runs = runScopes(useQuery(traceLevelsQuery(scope)).data?.access);
  const permissions = useQuery(tenantQuery(scope)).data?.permissions ?? [];
  const repository = event.references.find((reference) => reference.role === 'Repository')?.object;
  // A connection made by an app is named by the app, and the workspace itself is not listed as an object.
  const named =
    (event.subject.name || event.subject.type === 'Finding') &&
    event.subject.type !== 'Tenant' &&
    !(event.subject.type === 'ClientConnection' && event.references.some((reference) => reference.role === 'Client'));
  const changed: Row[] = [
    ...changeRows(event).map((row) => [row.label, row.value] as Row),
    ...(named
      ? [
          [
            objectTypeLabels[event.subject.type],
            <ObjectLink object={event.subject} repository={repository} permissions={permissions} plain={deletes(event.action)} />,
          ] as Row,
        ]
      : []),
    ...event.references.map(
      (reference) => [roleLabels[reference.role], <ObjectLink object={reference.object} permissions={permissions} />] as Row,
    ),
    ...(event.subject.type === 'Build' ? [['Index ID', <span className="font-mono text-code">{event.subject.key}</span>] as Row] : []),
  ];
  const made: Row[] = [
    [
      'Person',
      event.actorIsSystem ? (
        'Corfedo'
      ) : (
        <span className="flex flex-wrap items-baseline gap-x-3">
          <ObjectLink object={{ type: 'Actor', key: event.actorId, name: event.actorName }} permissions={permissions} />
          <button type="button" className="link text-muted-foreground" onClick={() => onFilter(event.actorId)}>
            Show their entries
          </button>
        </span>
      ),
    ],
    ['Time', exactTime(event.createdAt)],
    ['Through', [sourceLabel(event), event.sourceName].filter(Boolean).join(' · ')],
    ...(event.runId && runs.all
      ? [
          [
            'AI trace',
            <Link to="/settings/traces/$runId" params={{ runId: event.runId }} search={{}} className={cellLink}>
              Open trace
            </Link>,
          ] as Row,
        ]
      : []),
    ...(event.clientName ? [['App', [event.clientName, event.clientVersion].filter(Boolean).join(' ')] as Row] : []),
    ...(event.userAgent ? [['Browser', <span title={event.userAgent}>{browserName(event.userAgent)}</span>] as Row] : []),
    ...(event.networkAddress ? [['Network address', <span className="font-mono text-code">{event.networkAddress}</span>] as Row] : []),
    ...(event.correlationId ? [['Request ID', <span className="font-mono text-code">{event.correlationId}</span>] as Row] : []),
  ];
  const part = (title: string, items: Row[]) => (
    <section>
      <h3 className="mb-1.5 text-xs font-medium text-muted-foreground">{title}</h3>
      <dl className="grid grid-cols-[max-content_minmax(0,1fr)] gap-x-6 gap-y-1">
        {items.map(([label, value], index) => (
          <div key={index} className="contents">
            <dt className="text-muted-foreground">{label}</dt>
            <dd className="break-words">{value}</dd>
          </div>
        ))}
      </dl>
    </section>
  );
  return (
    <div className="grid gap-x-12 gap-y-4 py-3 text-sm md:grid-cols-2 md:pl-24">
      {changed.length > 0 && part('What changed', changed)}
      {part('How it was made', made)}
    </div>
  );
}
