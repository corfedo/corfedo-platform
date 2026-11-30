import { createContext, useContext, useId, useState, type ReactNode } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Link, Outlet, useNavigate, useSearch } from '@tanstack/react-router';
import {
  AlertTriangleIcon,
  CheckCircle2Icon,
  EllipsisIcon,
  Loader2Icon,
  PlusIcon,
  RefreshCwIcon,
  SearchIcon,
  XCircleIcon,
} from 'lucide-react';
import {
  browserChangeForgeConnection,
  browserDeleteForgeConnection,
  browserSaveForgeSync,
  browserTestForgeConnection,
  type BrowserDiscoveryRule,
  type BrowserForgeConnection,
  type BrowserForgeConnectionSave,
  type BrowserForgeConnectionTest,
  type BrowserSyncRun,
} from '../../api/generated';
import { nameFailure, responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { offered, useWriteAction } from '../../app/writeAction';
import { WriteButton, WriteMenuItem } from '../../components/corfedo/WriteButton';
import { Callout, Failure, Loading, PageTitle, routeTab, routeTabs, Section } from '../../components/Primitives';
import { DialogSetting, SelectSetting, SettingDialog, SettingRows, type SettingDialogClose } from '../../components/corfedo/SettingRows';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { DataTable, RowLink } from '../../components/corfedo/DataTable';
import { useDialog } from '../../components/corfedo/dialogs';
import { ForgeIcon } from '../repositories/parts';
import { RepositoryTable } from '../repositories/RepositoryTable';
import type { DirectorySearch } from '../repositories/search';
import { Field } from '../connect/ApiKeyForm';
import { ago } from '../../lib/time';
import { credential, host, kindInfo, missingField, providerLabels } from './kinds';
import {
  attention,
  categoryText,
  changeCheckIntervals,
  count,
  date,
  dateTime,
  discoveryIntervals,
  expiresSoon,
  intervalLabel,
  scheduleLine,
  selection,
  time,
} from './model';
import { ActivityTable, CredentialFields, HealthBadges, KindIcon, lastCheckColumn, RunStatus, SyncProgress, useSyncRequest } from './parts';
import { refreshSources, sourceKeys, activityQuery, connectionQuery, rulesQuery } from './queries';
import { DeleteRule } from './DeleteRule';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuTrigger } from '@/components/ui/dropdown-menu';
import { Input } from '@/components/ui/input';
import { cn } from '@/lib/utils';

/** Builds a change of the connection that keeps provider, kind and origin; omitting the credential keeps the stored one. */
function change(
  connection: BrowserForgeConnection,
  update: Partial<Pick<BrowserForgeConnectionSave, 'name' | 'enabled' | 'credential'>>,
): BrowserForgeConnectionSave {
  return {
    provider: connection.provider,
    credentialKind: connection.credentialKind,
    name: connection.name,
    enabled: connection.enabled,
    expectedRevision: connection.revision,
    ...update,
  };
}

/** What the connection's views share: the connection, its rules and the run requests the header and the rules start. */
type ConnectionContext = {
  connection: BrowserForgeConnection;
  rules: BrowserDiscoveryRule[];
  rulesPending: boolean;
  rulesError: unknown;
  writable: boolean;
  sync: ReturnType<typeof useSyncRequest>;
  store: (next: BrowserForgeConnection) => void;
};
const Context = createContext<ConnectionContext | null>(null);
const useConnection = () => useContext(Context)!;

/**
 * A source connection's header and route tabs: Overview, Repositories, Rules, Activity
 * and Settings. Run discovery and Check for changes start runs on the server; the header follows their progress while the page is open.
 * The header shows the connection's state: Disable is in its ⋯ menu, and a disabled connection offers Enable and says what it stops.
 */
export function ConnectionLayout({ connectionId }: { connectionId: string }) {
  const scope = useSecurityScope();
  const query = useQuery(connectionQuery(scope, connectionId));
  const rules = useQuery(rulesQuery(scope));
  const trail = (
    <Link to="/settings/sources" className="hover:underline">
      Sources
    </Link>
  );
  // A failed background refresh keeps the loaded connection.
  if (!query.data)
    return (
      <>
        <PageTitle title="Connection" trail={trail} />
        {query.isError ? <Failure error={query.error} retry={() => void query.refetch()} /> : <Loading>Loading connection…</Loading>}
      </>
    );
  return (
    <Connection
      connection={query.data}
      rules={(rules.data ?? []).filter((rule) => rule.forgeConnectionId === connectionId)}
      rulesPending={rules.isPending}
      rulesError={rules.error}
      trail={trail}
    />
  );
}

function Connection({
  connection,
  rules,
  rulesPending,
  rulesError,
  trail,
}: {
  connection: BrowserForgeConnection;
  rules: BrowserDiscoveryRule[];
  rulesPending: boolean;
  rulesError: unknown;
  trail: ReactNode;
}) {
  const scope = useSecurityScope();
  const write = useWriteAction('SourcesWrite');
  const writable = offered(write);
  const sync = useSyncRequest(connection.forgeConnectionId);
  const [tested, setTested] = useState<BrowserForgeConnectionTest | null>(null);
  const info = kindInfo(connection.credentialKind);
  const store = (next: BrowserForgeConnection) => {
    scope.queries.setQueryData(sourceKeys.connection(scope, next.forgeConnectionId), next);
    refreshSources(scope);
  };
  const test = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserTestForgeConnection({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { connectionId: connection.forgeConnectionId },
          }),
        ),
      ),
    onSuccess: (result) => {
      setTested(result);
      store(result.connection);
    },
  });
  const enable = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserChangeForgeConnection({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { connectionId: connection.forgeConnectionId },
            body: change(connection, { enabled: true }),
          }),
        ),
      ),
    onSuccess: store,
  });
  const dialog = useDialog<'disable'>();
  const runnable = writable && connection.enabled;
  const params = { connectionId: connection.forgeConnectionId };
  return (
    <Context.Provider value={{ connection, rules, rulesPending, rulesError, writable, sync, store }}>
      <PageTitle
        title={connection.name}
        page={`${connection.name} · Sources`}
        trail={trail}
        icon={<ForgeIcon provider={connection.provider} />}
        badges={<HealthBadges connection={connection} />}
        actions={
          <>
            <WriteButton
              action={write}
              variant="outline"
              disabled={test.isPending}
              onClick={() => {
                setTested(null);
                test.mutate();
              }}
            >
              {test.isPending && <Loader2Icon className="animate-spin" aria-hidden="true" />}Test connection
            </WriteButton>
            {runnable && rules.some((rule) => rule.enabled) && (
              <WriteButton action={write} variant="outline" disabled={sync.isPending} onClick={() => sync.mutate({ kind: 'Discovery' })}>
                <SearchIcon aria-hidden="true" />
                Run discovery
              </WriteButton>
            )}
            {runnable && (
              <WriteButton action={write} variant="outline" disabled={sync.isPending} onClick={() => sync.mutate({ kind: 'ChangeCheck' })}>
                <RefreshCwIcon aria-hidden="true" />
                Check for changes
              </WriteButton>
            )}
            {writable && !connection.enabled && (
              <WriteButton action={write} disabled={enable.isPending} onClick={() => enable.mutate()}>
                {enable.isPending ? 'Enabling…' : 'Enable'}
              </WriteButton>
            )}
            {writable && connection.enabled && (
              <DropdownMenu>
                <DropdownMenuTrigger asChild>
                  <Button variant="ghost" size="icon" aria-label={`More actions for ${connection.name}`}>
                    <EllipsisIcon />
                  </Button>
                </DropdownMenuTrigger>
                <DropdownMenuContent align="end" onCloseAutoFocus={dialog.menuClosed}>
                  <DropdownMenuItem variant="destructive" onSelect={() => dialog.choose('disable')}>
                    Disable
                  </DropdownMenuItem>
                </DropdownMenuContent>
              </DropdownMenu>
            )}
          </>
        }
      >
        <span className="inline-flex flex-wrap items-center gap-x-2">
          <KindIcon kind={connection.credentialKind} className="size-4" />
          {info.label}
          {connection.credentialKind === 'GiteaToken' && ` · ${providerLabels[connection.provider]}`}
          <span aria-hidden="true">·</span>
          <span className="font-mono text-code">{host(connection.forgeOrigin)}</span>
        </span>
      </PageTitle>
      <div className="mb-4 grid gap-4 empty:hidden">
        {tested && <TestResult result={tested} />}
        {test.isError && <Failure className="my-0" error={test.error} title="The test did not run" />}
        {enable.isError && <Failure className="my-0" error={enable.error} title="The connection was not enabled" />}
        {!connection.enabled && (
          <Callout tone="warning" title="Disabled.">
            Discovery, change checks and indexing do not use this connection. Its repositories stay searchable at their last indexed commit.
          </Callout>
        )}
        <SyncProgress filter={{ connectionId: connection.forgeConnectionId }} request={sync} />
      </div>
      <nav aria-label="Connection" className={cn(routeTabs, '-mt-2 mb-6')}>
        <Link to="/settings/sources/$connectionId" params={params} activeOptions={{ exact: true }} className={routeTab}>
          Overview
        </Link>
        <Link to="/settings/sources/$connectionId/repositories" params={params} className={routeTab}>
          Repositories
        </Link>
        <Link to="/settings/sources/$connectionId/rules" params={params} className={routeTab}>
          Rules
        </Link>
        <Link to="/settings/sources/$connectionId/activity" params={params} className={routeTab}>
          Activity
        </Link>
        <Link to="/settings/sources/$connectionId/settings" params={params} className={routeTab}>
          Settings
        </Link>
      </nav>
      <Outlet />
      {dialog.shown === 'disable' && <DisableConnection connection={connection} onClose={dialog.close} onSaved={store} />}
    </Context.Provider>
  );
}

/** Overview: health, credential, checks and synchronization, with one callout when the connection needs attention. */
export function ConnectionOverview() {
  const { connection, rules, writable, store } = useConnection();
  const [replacing, setReplacing] = useState(false);
  const discovered = connection.lastDiscoveryAt ? `Last discovery ${ago(connection.lastDiscoveryAt)}` : 'No discovery yet';
  const info = kindInfo(connection.credentialKind);
  const reason = attention(connection);
  return (
    <>
      <div className="mb-6 grid gap-4 empty:hidden">
        {reason && (
          <div role="status" className="flex flex-wrap items-center gap-x-3 gap-y-2 rounded-lg bg-warning-container px-4 py-3 text-warning">
            <AlertTriangleIcon className="size-4 shrink-0" aria-hidden="true" />
            <span className="min-w-0 flex-1 text-foreground">{reason}</span>
            {writable && (
              <Button size="sm" variant="outline" disabled={replacing} onClick={() => setReplacing(true)}>
                Replace credential
              </Button>
            )}
          </div>
        )}
        {replacing && (
          <ReplaceCredential
            connection={connection}
            onDone={(next) => {
              if (next) {
                store(next);
                focusTitle();
              }
              setReplacing(false);
            }}
          />
        )}
      </div>
      <dl className="surface-group divide-y divide-hairline">
        <Row label="Origin">
          <span className="font-mono text-code">{connection.forgeOrigin}</span>
        </Row>
        <Row label="Credential">
          {info.label}
          <span className="text-muted-foreground"> · Saved, last changed {date(connection.credentialRotatedAt)}</span>
        </Row>
        {connection.credentialExpiresAt && (
          <Row label="Expires">
            <span className={expiresSoon(connection) ? 'text-warning' : undefined}>{date(connection.credentialExpiresAt)}</span>
          </Row>
        )}
        <Row label="Last check">
          {dateTime(connection.lastCheckedAt) ?? 'Never'}
          {connection.lastSucceededAt && connection.lastSucceededAt !== connection.lastCheckedAt && (
            <span className="text-muted-foreground"> · last succeeded {dateTime(connection.lastSucceededAt)}</span>
          )}
        </Row>
        {connection.lastErrorCategory && (
          <Row label="Last error">
            {categoryText[connection.lastErrorCategory]}
            <span className="block text-muted-foreground tabular">{dateTime(connection.lastErrorAt)}</span>
          </Row>
        )}
        <Row label="Live sync">{connection.liveSync === 'Unsupported' ? 'Not supported for this credential' : 'Not configured'}</Row>
        <Row label="Repositories">
          <span className="tabular">{count(connection.repositoryCount)} linked</span>
        </Row>
        <Row label="Sync">
          <span className="block tabular">
            {scheduleLine(
              connection.lastChangeCheckAt ? `Checked for changes ${ago(connection.lastChangeCheckAt)}` : 'Not checked for changes yet',
              connection.nextChangeCheckAt,
              connection.changeCheckMinutes,
            )}
          </span>
          <span className="block tabular">
            {rules.some((rule) => rule.enabled)
              ? scheduleLine(discovered, connection.nextDiscoveryAt, connection.discoveryMinutes)
              : `${discovered} · No enabled rules`}
          </span>
          {connection.rateLimitedUntil && (
            <span className="block text-warning tabular">Rate limited until {time(connection.rateLimitedUntil)}</span>
          )}
        </Row>
      </dl>
    </>
  );
}

/** Discovery rules: which repositories the connection adds. */
export function ConnectionRules() {
  const { connection, rules, rulesPending, rulesError, writable, sync } = useConnection();
  return (
    <>
      <div className="mb-4 flex flex-wrap items-center justify-between gap-3">
        <p className="max-w-[75ch] text-muted-foreground">
          Rules choose which repositories this source adds. Discovery never grants access to code.
        </p>
        {writable && (
          <Button asChild variant="outline">
            <Link to="/settings/sources/$connectionId/rules/new" params={{ connectionId: connection.forgeConnectionId }}>
              <PlusIcon aria-hidden="true" />
              Add rule
            </Link>
          </Button>
        )}
      </div>
      {rulesPending ? (
        <Loading>Loading rules…</Loading>
      ) : rulesError ? (
        <Failure error={rulesError} />
      ) : rules.length === 0 ? (
        <p className="text-muted-foreground">No rules yet. Add one to choose repositories from this connection.</p>
      ) : (
        <RuleTable
          connection={connection}
          rules={rules}
          writable={writable}
          running={sync.isPending}
          onRun={(rule) => sync.mutate({ kind: 'Discovery', ruleId: rule.ruleId })}
        />
      )}
    </>
  );
}

/** Activity: the connection's discovery and change-check runs, newest first. */
export function ConnectionActivity() {
  const { connection, rules } = useConnection();
  return (
    <>
      <p className="mb-4 max-w-[75ch] text-muted-foreground">
        What ran for this source. Scheduled change checks that found nothing to index are not listed.
      </p>
      <ActivityTable
        filter={{ connectionId: connection.forgeConnectionId }}
        connectionId={connection.forgeConnectionId}
        ruleNames={new Set(rules.map((rule) => rule.ruleId))}
      />
    </>
  );
}

/** Repositories: the directory of repositories this connection links, with what the last change check saw. */
export function ConnectionRepositories() {
  const { connection } = useConnection();
  const search = useSearch({ from: '/workspace/settings/sources/$connectionId/repositories' }) as DirectorySearch;
  const navigate = useNavigate({ from: '/settings/sources/$connectionId/repositories' });
  return (
    <RepositoryTable
      search={{ ...search, source: connection.forgeConnectionId }}
      source={connection.forgeConnectionId}
      columns={[lastCheckColumn]}
      builds
      onSearch={(next, replace = false) => navigate({ search: (previous) => ({ ...previous, ...next, source: undefined }), replace })}
      link={(row, name) => (
        <RowLink to="/settings/repositories/$repositoryId" params={{ repositoryId: row.repositoryId }} className="min-w-0 truncate">
          {name}
        </RowLink>
      )}
    />
  );
}

/** Settings: name, credential and schedules as setting rows, then deletion. */
export function ConnectionSettings() {
  const { connection, rules, writable, store } = useConnection();
  const [panel, setPanel] = useState<'delete' | null>(null);
  const info = kindInfo(connection.credentialKind);
  return (
    <>
      <SettingRows>
        <DialogSetting
          name="Name"
          action="Rename"
          label="Rename connection"
          writable={writable}
          value={<span className="text-foreground">{connection.name}</span>}
          dialog={(close) => <Rename connection={connection} onClose={close} onSaved={store} />}
        />
        <DialogSetting
          name="Credential"
          action="Replace credential"
          writable={writable}
          value={`${info.label} · Saved, last changed ${date(connection.credentialRotatedAt)}`}
          dialog={(close) => (
            <ReplaceCredential
              connection={connection}
              onDone={(next) => {
                if (next) {
                  store(next);
                  close('saved');
                } else close();
              }}
            />
          )}
        />
        <ScheduleSetting
          connection={connection}
          onSaved={store}
          name="Check for changes"
          field="changeCheckMinutes"
          intervals={changeCheckIntervals}
          minimum={connection.minimumChangeCheckMinutes}
        />
        <ScheduleSetting
          connection={connection}
          onSaved={store}
          name="Find new repositories"
          field="discoveryMinutes"
          intervals={discoveryIntervals}
          minimum={connection.minimumDiscoveryMinutes}
        />
      </SettingRows>
      {writable && (
        <Section
          title="Delete connection"
          className="mt-8 border-t pt-6"
          description="Removes this connection with its rules, runs and repository links. Repositories stay searchable at their last indexed commit but are not indexed again until another connection links them."
        >
          <Button variant="destructive" className="w-fit" onClick={() => setPanel('delete')}>
            Delete connection
          </Button>
        </Section>
      )}
      {panel === 'delete' && <DeleteConnection connection={connection} rules={rules.length} onClose={() => setPanel(null)} />}
    </>
  );
}

// A replaced credential resolves the callout that opened it, so focus moves to the page title instead of the removed button.
function focusTitle() {
  requestAnimationFrame(() => {
    if (!document.activeElement || document.activeElement === document.body) document.querySelector<HTMLElement>('#main h1')?.focus();
  });
}

/** One sync schedule: the intervals the installation allows for the provider, or Manual only, which keeps the header action. */
function ScheduleSetting({
  connection,
  onSaved,
  name,
  field,
  intervals,
  minimum,
}: {
  connection: BrowserForgeConnection;
  onSaved: (connection: BrowserForgeConnection) => void;
  name: string;
  field: 'changeCheckMinutes' | 'discoveryMinutes';
  intervals: number[];
  minimum: number | string;
}) {
  const write = useWriteAction('SourcesWrite');
  const scope = useSecurityScope();
  const current = connection[field] == null ? 'manual' : String(Number(connection[field]));
  const options = [
    ...intervals
      .filter((minutes) => minutes >= Number(minimum))
      .map((minutes) => ({ value: String(minutes), label: intervalLabel(minutes) })),
    { value: 'manual', label: 'Manual only' },
  ];
  const save = useMutation({
    mutationFn: (value: string) =>
      scope.run((signal) =>
        responseData(
          browserSaveForgeSync({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { connectionId: connection.forgeConnectionId },
            body: {
              changeCheckMinutes: connection.changeCheckMinutes,
              discoveryMinutes: connection.discoveryMinutes,
              [field]: value === 'manual' ? null : Number(value),
              expectedRevision: connection.revision,
            },
          }),
        ),
      ),
    onSuccess: onSaved,
  });
  const action = field === 'changeCheckMinutes' ? 'Check for changes' : 'Run discovery';
  return (
    <SelectSetting
      name={name}
      value={current}
      options={options}
      write={write}
      save={save}
      description={
        current === 'manual' ? `Runs only when you choose ${action}.` : `How often it runs. ${action} at the top of the page runs it now.`
      }
      failure="The schedule was not saved"
    />
  );
}

function Row({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="grid gap-x-4 gap-y-1 px-4 py-2.5 sm:grid-cols-[10rem_minmax(0,1fr)]">
      <dt className="text-muted-foreground">{label}</dt>
      <dd>{children}</dd>
    </div>
  );
}

function TestResult({ result }: { result: BrowserForgeConnectionTest }) {
  return result.succeeded ? (
    <p role="status" className="flex items-center gap-2">
      <CheckCircle2Icon className="size-4 text-success" aria-hidden="true" />
      The connection works.
      <span className="text-muted-foreground tabular">Checked {dateTime(result.connection.lastCheckedAt)}</span>
    </p>
  ) : (
    <p role="alert" className="flex items-start gap-2">
      <XCircleIcon className="mt-0.5 size-4 shrink-0 text-danger" aria-hidden="true" />
      {result.errorCategory ? categoryText[result.errorCategory] : 'The test failed.'}
    </p>
  );
}

function RuleTable({
  connection,
  rules,
  writable,
  running,
  onRun,
}: {
  connection: BrowserForgeConnection;
  rules: BrowserDiscoveryRule[];
  writable: boolean;
  running: boolean;
  onRun: (rule: BrowserDiscoveryRule) => void;
}) {
  const write = useWriteAction('SourcesWrite');
  const scope = useSecurityScope();
  const runs = useQuery(activityQuery(scope, { connectionId: connection.forgeConnectionId, kind: 'Discovery' }));
  const latest = (ruleId: string) => runs.data?.runs.find((run) => run.ruleId === ruleId);
  const removing = useDialog<BrowserDiscoveryRule>();
  const link = (rule: BrowserDiscoveryRule) => (
    <RowLink
      to="/settings/sources/$connectionId/rules/$ruleId"
      params={{ connectionId: connection.forgeConnectionId, ruleId: rule.ruleId }}
      className="font-medium"
    >
      {rule.name}
    </RowLink>
  );
  const last = (run?: BrowserSyncRun) =>
    run ? (
      <span className="inline-flex flex-wrap items-center gap-2">
        <RunStatus run={run} />
        <span className="text-muted-foreground tabular">{date(run.startedAt)}</span>
      </span>
    ) : (
      <span className="text-muted-foreground">Never run</span>
    );
  const actions = (rule: BrowserDiscoveryRule) =>
    writable && (
      <DropdownMenu>
        <DropdownMenuTrigger asChild>
          <Button variant="ghost" size="icon-sm" aria-label={`Actions for ${rule.name}`}>
            <EllipsisIcon />
          </Button>
        </DropdownMenuTrigger>
        <DropdownMenuContent align="end" onCloseAutoFocus={removing.menuClosed}>
          <WriteMenuItem action={write} disabled={running || !rule.enabled || !connection.enabled} onSelect={() => onRun(rule)}>
            Run now
          </WriteMenuItem>
          <DropdownMenuItem asChild>
            <Link
              to="/settings/sources/$connectionId/rules/$ruleId"
              params={{ connectionId: connection.forgeConnectionId, ruleId: rule.ruleId }}
            >
              Open
            </Link>
          </DropdownMenuItem>
          <DropdownMenuItem variant="destructive" onSelect={() => removing.choose(rule)}>
            Delete
          </DropdownMenuItem>
        </DropdownMenuContent>
      </DropdownMenu>
    );
  return (
    <>
      <DataTable
        caption="Discovery rules"
        rows={rules}
        rowKey={(rule) => rule.ruleId}
        empty={null}
        columns={[
          { header: 'Rule', primary: true, cell: (rule) => link(rule) },
          { header: 'Selects', maxWidth: 'md', cell: (rule) => selection(rule) },
          { header: 'Archived', muted: true, cell: (rule) => (rule.includeArchived ? 'Included' : 'Skipped') },
          { header: 'Automatic indexing', muted: true, cell: (rule) => (rule.indexAutomatically ? 'On' : 'Off') },
          { header: 'Enabled', muted: true, cell: (rule) => (rule.enabled ? 'Yes' : <Badge>Disabled</Badge>) },
          { header: 'Last run', cell: (rule) => last(latest(rule.ruleId)) },
          { header: 'Actions', type: 'actions', cell: (rule) => actions(rule) },
        ]}
      />
      {removing.shown && <DeleteRule rule={removing.shown} onClose={removing.close} />}
    </>
  );
}

/** Tests a new credential in a dialog and stores it in place of the current one. */
function ReplaceCredential({
  connection,
  onDone,
}: {
  connection: BrowserForgeConnection;
  onDone: (connection?: BrowserForgeConnection) => void;
}) {
  const write = useWriteAction('SourcesWrite');
  const scope = useSecurityScope();
  const id = useId();
  const [values, setValues] = useState<Record<string, string>>({});
  const [attempted, setAttempted] = useState(false);
  const missing = missingField(connection.credentialKind, values)?.name;
  const replace = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserChangeForgeConnection({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { connectionId: connection.forgeConnectionId },
            body: change(connection, { credential: credential(connection.credentialKind, values) }),
          }),
        ),
      ),
    onSuccess: (next) => onDone(next),
  });
  const submit = () => {
    setAttempted(true);
    if (!missing) replace.mutate();
  };
  return (
    <SettingDialog
      title="Replace credential"
      wide
      action="Test and replace"
      pendingAction="Testing…"
      write={write}
      pending={replace.isPending}
      error={replace.error}
      errorTitle="The credential was not replaced"
      onSubmit={submit}
      onClose={() => onDone()}
      description={`The new credential is tested before it replaces the current one. Access needed: ${kindInfo(connection.credentialKind).access}`}
    >
      <CredentialFields
        kind={connection.credentialKind}
        idPrefix={id}
        values={values}
        onChange={(field, value) => setValues((current) => ({ ...current, [field]: value }))}
        invalid={attempted ? missing : undefined}
      />
    </SettingDialog>
  );
}

function Rename({
  connection,
  onClose,
  onSaved,
}: {
  connection: BrowserForgeConnection;
  onClose: SettingDialogClose;
  onSaved: (connection: BrowserForgeConnection) => void;
}) {
  const write = useWriteAction('SourcesWrite');
  const scope = useSecurityScope();
  const id = useId();
  const [name, setName] = useState(connection.name);
  const save = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserChangeForgeConnection({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { connectionId: connection.forgeConnectionId },
            body: change(connection, { name: name.trim() }),
          }),
        ),
      ),
    onSuccess: (next) => {
      onSaved(next);
      onClose('saved');
    },
  });
  const failure = nameFailure(save.error);
  const nameError = !name.trim() ? 'Enter a name.' : failure.name;
  return (
    <SettingDialog
      title="Rename connection"
      action="Save"
      write={write}
      ready={name.trim() !== '' && name.trim() !== connection.name}
      pending={save.isPending}
      error={failure.other}
      errorTitle="The name was not saved"
      onSubmit={() => save.mutate()}
      onClose={onClose}
    >
      <Field id={`${id}-name`} label="Name" error={nameError}>
        <Input
          id={`${id}-name`}
          value={name}
          onChange={(event) => setName(event.target.value)}
          maxLength={200}
          autoComplete="off"
          aria-invalid={!!nameError}
        />
      </Field>
    </SettingDialog>
  );
}

const counted = (value: number | string, noun: string) => `${count(value)} ${noun}${Number(value) === 1 ? '' : 's'}`;

function DeleteConnection({ connection, rules, onClose }: { connection: BrowserForgeConnection; rules: number; onClose: () => void }) {
  const write = useWriteAction('SourcesWrite');
  const scope = useSecurityScope();
  const navigate = useNavigate();
  const remove = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserDeleteForgeConnection({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { connectionId: connection.forgeConnectionId },
            body: { expectedRevision: connection.revision },
          }),
        ),
      ),
    // The list is shown before the reads are refreshed, so the deleted connection's page does not read it again.
    onSuccess: (result) => {
      const removed =
        `Deleted ${connection.name}: ${counted(result.removedRuleCount, 'rule')}, ${counted(result.removedRunCount, 'run')} and ` +
        `${counted(result.removedRepositoryLinkCount, 'repository link')} removed.`;
      void navigate({ to: '/settings/sources', replace: true, state: { sourceDeleted: removed } }).then(() => refreshSources(scope));
    },
  });
  return (
    <ConfirmDialog
      write={write}
      title={`Delete ${connection.name}?`}
      description={
        <p>
          Its {counted(rules, 'discovery rule')}, their runs and its {counted(connection.repositoryCount, 'repository link')} are removed
          with the stored credential. Repositories stay searchable at their last indexed commit but are not indexed again until another
          connection links them.
        </p>
      }
      action="Delete connection"
      pendingAction="Deleting…"
      destructive
      pending={remove.isPending}
      error={remove.error ?? undefined}
      errorTitle="The connection was not deleted"
      onConfirm={() => remove.mutate()}
      onClose={onClose}
    />
  );
}

/** Disabling stops the connection's discovery, change checks and builds, and runs in progress; published indexes stay searchable. */
function DisableConnection({
  connection,
  onClose,
  onSaved,
}: {
  connection: BrowserForgeConnection;
  onClose: () => void;
  onSaved: (connection: BrowserForgeConnection) => void;
}) {
  const write = useWriteAction('SourcesWrite');
  const scope = useSecurityScope();
  const disable = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserChangeForgeConnection({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { connectionId: connection.forgeConnectionId },
            body: change(connection, { enabled: false }),
          }),
        ),
      ),
    onSuccess: (next) => {
      onSaved(next);
      onClose();
    },
  });
  return (
    <ConfirmDialog
      write={write}
      title={`Disable ${connection.name}?`}
      destructive
      action="Disable"
      pendingAction="Disabling…"
      description={
        <p>
          Discovery, change checks and indexing through this connection stop, including runs in progress. Its repositories stay searchable
          at their last indexed commit, and another connection that links them can still index them.
        </p>
      }
      pending={disable.isPending}
      error={disable.error ?? undefined}
      errorTitle="The connection was not disabled"
      onConfirm={() => disable.mutate()}
      onClose={onClose}
    />
  );
}
