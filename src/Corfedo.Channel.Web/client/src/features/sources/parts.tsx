import { useEffect, useRef, useState } from 'react';
import { keepPreviousData, useMutation, useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import {
  AlertTriangleIcon,
  AppWindowIcon,
  CheckCircle2Icon,
  CircleSlashIcon,
  ClockIcon,
  GitBranchIcon,
  KeyRoundIcon,
  Loader2Icon,
  WifiOffIcon,
  XCircleIcon,
} from 'lucide-react';
import {
  browserRequestForgeSync,
  type BrowserForgeConnection,
  type BrowserForgeCredentialKind,
  type BrowserRepositoryDirectoryEntry,
  type BrowserSyncKind,
  type BrowserSyncRun,
} from '../../api/generated';
import { responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { Failure, Loading, Status } from '../../components/Primitives';
import { Pager, useSectionPages } from '../../components/corfedo/Pager';
import { BrandMark } from '../../components/corfedo/brand/BrandMark';
import { DataTable, cellLink, type Column } from '../../components/corfedo/DataTable';
import { SegmentedControl } from '../../components/corfedo/SegmentedControl';
import { Field } from '../connect/ApiKeyForm';
import { ago } from '../../lib/time';
import { shortCommit } from '../repositories/model';
import { kindInfo } from './kinds';
import type { SourceOption } from './options';
import { categoryLabel, count, dateTime, duration, kindLabel, progress, runState, time, transient } from './model';
import { refreshSources, type ActivityFilter, activityQuery } from './queries';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Textarea } from '@/components/ui/textarea';
import { cn } from '@/lib/utils';

export function KindIcon({ kind, className }: { kind: BrowserForgeCredentialKind; className?: string }) {
  const Icon = kindInfo(kind).icon === 'app' ? AppWindowIcon : KeyRoundIcon;
  return <Icon className={className} aria-hidden="true" />;
}

/** The forge's logo for a setup option, or a Lucide icon in the foreground color where the option has no mark. */
export function OptionIcon({ option, className }: { option: SourceOption; className?: string }) {
  return option.mark ? (
    <BrandMark mark={option.mark} className={className} />
  ) : (
    <GitBranchIcon className={cn('shrink-0 text-foreground', className)} aria-hidden="true" />
  );
}

/** The connection's state, plus a transient failure that does not change it. */
export function HealthBadges({ connection }: { connection: BrowserForgeConnection }) {
  return (
    <span className="inline-flex flex-wrap items-center gap-1.5">
      {connection.health === 'Healthy' ? (
        <Badge variant="success">
          <CheckCircle2Icon />
          Healthy
        </Badge>
      ) : connection.health === 'NeedsAttention' ? (
        <Badge variant="warning">
          <AlertTriangleIcon />
          Needs attention
        </Badge>
      ) : (
        <Badge>
          <CircleSlashIcon />
          Disabled
        </Badge>
      )}
      {connection.health !== 'Disabled' && transient(connection.lastErrorCategory) && (
        <Badge variant="outline">
          <WifiOffIcon />
          {categoryLabel[connection.lastErrorCategory!]}
        </Badge>
      )}
    </span>
  );
}

export function RunStatus({ run }: { run: BrowserSyncRun }) {
  switch (runState(run)) {
    case 'completed':
      return (
        <Badge variant="success">
          <CheckCircle2Icon />
          Completed
        </Badge>
      );
    case 'limit':
      return (
        <Badge variant="warning">
          <AlertTriangleIcon />
          Page limit reached
        </Badge>
      );
    case 'failed':
      return (
        <Badge variant="danger">
          <XCircleIcon />
          {categoryLabel[run.failureCategory!]}
        </Badge>
      );
    case 'cancelled':
      return (
        <Badge>
          <CircleSlashIcon />
          Stopped after a settings change
        </Badge>
      );
    case 'waiting':
      return (
        <Badge variant="warning">
          <ClockIcon />
          {run.waitingUntil
            ? `Waiting for rate limit until ${time(run.waitingUntil)}`
            : `${categoryLabel[run.failureCategory!]} · will retry`}
        </Badge>
      );
    default:
      return (
        <Badge variant="info">
          <Loader2Icon className="motion-safe:animate-spin" />
          Running
        </Badge>
      );
  }
}

/** Write-only credential inputs of one kind. Values never come from the server. */
export function CredentialFields({
  kind,
  idPrefix,
  values,
  onChange,
  invalid,
}: {
  kind: BrowserForgeCredentialKind;
  idPrefix: string;
  values: Record<string, string>;
  onChange: (name: string, value: string) => void;
  invalid?: string;
}) {
  return (
    <>
      {kindInfo(kind).fields.map((field) => {
        const id = `${idPrefix}-${field.name}`;
        const error = invalid === field.name ? `Enter the ${field.label.toLowerCase()}.` : undefined;
        const common = {
          id,
          value: values[field.name] ?? '',
          placeholder: field.placeholder,
          'aria-invalid': !!error,
          'aria-describedby': field.hint ? `${id}-hint` : undefined,
          autoComplete: 'off',
          spellCheck: false,
        };
        return (
          <Field key={field.name} id={id} label={field.label} hint={field.hint} error={error}>
            {field.multiline ? (
              <Textarea
                {...common}
                rows={6}
                onChange={(event) => onChange(field.name, event.target.value)}
                className="max-w-[30rem] font-mono text-code field-sizing-fixed aria-invalid:border-danger"
              />
            ) : (
              <Input
                {...common}
                type={field.secret ? 'password' : 'text'}
                onChange={(event) => onChange(field.name, event.target.value)}
                className={field.secret ? 'max-w-[30rem] font-mono' : 'max-w-[20rem]'}
              />
            )}
          </Field>
        );
      })}
    </>
  );
}

/** Starts a discovery (of every enabled rule, or one) or a change check on the server; the activity reads then follow it. */
export function useSyncRequest(connectionId: string) {
  const scope = useSecurityScope();
  return useMutation({
    mutationFn: ({ kind, ruleId }: { kind: BrowserSyncKind; ruleId?: string }) =>
      scope.run((signal) =>
        responseData(
          browserRequestForgeSync({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { connectionId },
            body: { kind, ruleId },
          }),
        ),
      ),
    onSettled: () => refreshSources(scope),
  });
}

/**
 * The active runs of a connection or rule with their progress, announced politely. Runs continue on the server when the page is
 * left; when the last one ends, the sources reads refresh so counts and times are current.
 */
export function SyncProgress({ filter, request }: { filter: ActivityFilter; request?: ReturnType<typeof useSyncRequest> }) {
  const scope = useSecurityScope();
  const query = useQuery(activityQuery(scope, filter));
  const active = query.data?.runs.filter((run) => run.status === 'Active') ?? [];
  const running = useRef(false);
  useEffect(() => {
    if (running.current && active.length === 0) refreshSources(scope);
    running.current = active.length > 0;
  }, [active.length]);
  if (request?.isError) return <Failure className="my-0" error={request.error} title="The run did not start" />;
  if (active.length === 0) return null;
  return (
    <ul role="status" className="grid gap-2">
      {active.map((run) => (
        <li key={run.runId} className="flex flex-wrap items-center gap-x-3 gap-y-1 rounded-lg border bg-card px-3 py-2">
          {run.waitingUntil ? (
            <ClockIcon className="size-4 text-warning" aria-hidden="true" />
          ) : (
            <Loader2Icon className="size-4 animate-spin text-muted-foreground motion-reduce:animate-none" aria-hidden="true" />
          )}
          <span className="min-w-0 flex-1">
            {run.kind === 'Discovery' ? `Finding repositories${run.ruleName ? ` for ${run.ruleName}` : ''}` : 'Checking for changes'}{' '}
            <span className="text-muted-foreground tabular">· {progress(run)}</span>
          </span>
          <span className="text-xs text-muted-foreground max-sm:basis-full max-sm:pl-7">Continues when you leave this page.</span>
        </li>
      ))}
    </ul>
  );
}

/** What a run found, as one line of counts for its kind; secondary counts appear when they are not zero. */
function results(run: BrowserSyncRun) {
  const counts: [number | string, string, boolean][] =
    run.kind === 'ChangeCheck'
      ? [
          [run.repositoriesChecked, 'checked', true],
          [run.repositoriesChanged, 'changed', false],
          [run.buildsRequested, 'indexing requested', false],
          [run.repositoriesFailed, 'failed', false],
        ]
      : [
          [run.repositoriesSeen, 'seen', true],
          [run.repositoriesSelected, 'selected', false],
          [run.repositoriesAdded, 'added', true],
          [run.repositoriesNoLongerMatched, 'no longer matched', false],
          [run.repositoriesUnavailable, 'unavailable', false],
        ];
  return counts
    .filter(([value, , always]) => always || Number(value) > 0)
    .map(([value, label]) => `${count(value)} ${label}`)
    .join(' · ');
}

type KindFilter = 'all' | BrowserSyncKind;

/** Discovery and change-check runs newest first, of one connection or one rule; a connection's list filters by type. */
export function ActivityTable({
  filter,
  connectionId,
  ruleNames,
}: {
  filter: ActivityFilter;
  connectionId: string;
  ruleNames: Set<string>;
}) {
  const scope = useSecurityScope();
  const [kind, setKind] = useState<KindFilter>('all');
  const listed = { ...filter, kind: kind === 'all' ? undefined : kind };
  const pages = useSectionPages(listed);
  const query = useQuery({ ...activityQuery(scope, listed, pages.cursor), placeholderData: keepPreviousData });
  const runs = query.data?.runs ?? [];
  const forRule = !!filter.ruleId;
  const rule = (run: BrowserSyncRun) =>
    !run.ruleId ? (
      <span className="text-muted-foreground">—</span>
    ) : ruleNames.has(run.ruleId) ? (
      <Link to="/settings/sources/$connectionId/rules/$ruleId" params={{ connectionId, ruleId: run.ruleId }} className={cellLink}>
        {run.ruleName}
      </Link>
    ) : (
      <span className="text-muted-foreground">{run.ruleName ?? 'Deleted rule'}</span>
    );
  return (
    <div className="grid gap-3">
      {!forRule && (
        <SegmentedControl
          label="Type"
          value={kind}
          onValueChange={setKind}
          className="w-fit"
          options={[
            { value: 'all', label: 'All' },
            { value: 'Discovery', label: 'Discovery' },
            { value: 'ChangeCheck', label: 'Change checks' },
          ]}
        />
      )}
      {query.isPending ? (
        <Loading>Loading activity…</Loading>
      ) : query.isError ? (
        <Failure error={query.error} retry={() => void query.refetch()} />
      ) : runs.length === 0 ? (
        <p className="text-muted-foreground">{forRule ? 'This rule has not run yet.' : 'Nothing has run yet.'}</p>
      ) : (
        <DataTable
          caption="Activity"
          rows={runs}
          rowKey={(run) => run.runId}
          empty={null}
          columns={[
            {
              header: 'Started',
              type: 'date',
              primary: true,
              cell: (run) => <span className="text-foreground">{dateTime(run.startedAt)}</span>,
            },
            ...(forRule ? [] : [{ header: 'Type', cell: (run: BrowserSyncRun) => kindLabel[run.kind] }]),
            {
              header: 'Trigger',
              cell: (run) =>
                run.trigger === 'Scheduled' ? (
                  'Scheduled'
                ) : (
                  <>Manual{run.requestedByName && <span className="text-muted-foreground"> · {run.requestedByName}</span>}</>
                ),
            },
            ...(forRule ? [] : [{ header: 'Rule', cell: rule }]),
            { header: 'Status', cell: (run) => <RunStatus run={run} /> },
            { header: 'Results', wrap: true, cell: (run) => <span className="block min-w-48 tabular">{results(run)}</span> },
            { header: 'Duration', type: 'date', narrow: 'hide', cell: (run) => duration(run) ?? '—' },
          ]}
          footer={<Pager next={query.data?.nextCursor ? () => pages.next(query.data.nextCursor!) : undefined} previous={pages.previous} />}
        />
      )}
    </div>
  );
}

type LastCheckFields = Pick<
  BrowserRepositoryDirectoryEntry,
  'lastCheckedAt' | 'lastSeenCommit' | 'lastCheckFailure' | 'failedAtLatestCommit'
>;

/**
 * A repository's latest change check: the commit it saw and when, and a failure at that commit or of the check. A check without a commit
 * or a failure found the repository without commits. A page that states the build failure elsewhere passes `buildFailure` false.
 */
export function LastCheck({ check, buildFailure = true }: { check: LastCheckFields; buildFailure?: boolean }) {
  if (check.lastCheckedAt && !check.lastSeenCommit && !check.lastCheckFailure)
    return (
      <span className="text-muted-foreground">
        No commits yet
        <time dateTime={check.lastCheckedAt} title={dateTime(check.lastCheckedAt)} className="tabular">
          {' '}
          · {ago(check.lastCheckedAt)}
        </time>
      </span>
    );
  return !check.lastCheckedAt ? (
    <span className="text-muted-foreground">Not checked yet</span>
  ) : (
    <span className="grid">
      <span className="tabular">
        <span className="font-mono text-code" title="Latest commit seen">
          {check.lastSeenCommit ? shortCommit(check.lastSeenCommit) : '—'}
        </span>
        <time dateTime={check.lastCheckedAt} title={dateTime(check.lastCheckedAt)} className="text-muted-foreground">
          {' '}
          · {ago(check.lastCheckedAt)}
        </time>
      </span>
      {check.failedAtLatestCommit
        ? buildFailure && (
            <>
              <span className="text-danger">Failed at this commit</span>
              <span className="text-muted-foreground">Reindex or wait for a new commit</span>
            </>
          )
        : check.lastCheckFailure && <span className="text-warning">{categoryLabel[check.lastCheckFailure]}</span>}
    </span>
  );
}

export const lastCheckColumn: Column<BrowserRepositoryDirectoryEntry> = {
  header: 'Last check',
  width: '14rem',
  wrap: true,
  cell: (row) => <LastCheck check={row} />,
};
