import { useState, type FormEvent } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { TriangleAlertIcon } from 'lucide-react';
import {
  browserChangeNetworkAddresses,
  browserSetAgentTraceLevels,
  type BrowserAgentTracesSetting,
  type BrowserAuditRetention,
  type BrowserTraceLevel,
} from '../../api/generated';
import { responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { useWriteAction } from '../../app/writeAction';
import { Failure, Loading, PageTitle, Section } from '../../components/Primitives';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { SavedStatus, SettingRow, SettingRows, SwitchSetting } from '../../components/corfedo/SettingRows';
import { timeSpanDays } from '../connect/policy';
import { WriteButton } from '../../components/corfedo/WriteButton';
import { useMinWidth } from '../../components/corfedo/PreviewAside';
import { tenantQuery } from '../access/queries';
import { CredentialMasking } from '../settings/CredentialMasking';
import { traceLevelsQuery } from './queries';
import { Checkbox } from '@/components/ui/checkbox';
import { Button } from '@/components/ui/button';
import { cn } from '@/lib/utils';

type Row = 'ownRuns' | 'everyRun';
type Levels = Record<Row, BrowserTraceLevel[]>;
const rows: { row: Row; label: string; description: string }[] = [
  { row: 'ownRuns', label: 'Your traces', description: 'Members see traces of their own answers.' },
  { row: 'everyRun', label: 'All traces', description: 'Administrators and AI administrators see every trace in the workspace.' },
];
const columns: { level: BrowserTraceLevel; label: string }[] = [
  { level: 'structure', label: 'Structure' },
  { level: 'content', label: 'Content' },
  { level: 'system_prompt', label: 'System prompt' },
  { level: 'costs', label: 'Costs' },
];
const unavailable = 'Not available on this installation';

/** Content, System prompt and Costs need Structure: checking one checks Structure, and clearing Structure clears the row. */
export function withLevel(levels: readonly BrowserTraceLevel[], level: BrowserTraceLevel, checked: boolean): BrowserTraceLevel[] {
  if (!checked) return level === 'structure' ? [] : levels.filter((item) => item !== level);
  const next = new Set([...levels, level, 'structure' as const]);
  return columns.map((column) => column.level).filter((item) => next.has(item));
}

/**
 * Whether a row's level can be checked: All traces levels need Structure, both within the installation's ceiling; System prompt there follows
 * AiManage and has no checkbox.
 */
export function allowedLevel(row: Row, level: BrowserTraceLevel, available: readonly BrowserTraceLevel[]) {
  return row === 'ownRuns' || (available.includes(level) && available.includes('structure'));
}

/** `/settings/privacy`: the workspace's privacy settings that exist, AI traces first. */
export function PrivacyPage() {
  const scope = useSecurityScope();
  const tenant = useQuery(tenantQuery(scope));
  const traceLevels = useQuery(traceLevelsQuery(scope));
  const showNetworkAddresses = tenant.data?.showNetworkAddresses;
  const traceSetting = traceLevels.data?.setting;
  const credentialMasking = tenant.data?.credentialMasking;
  return (
    <>
      <PageTitle title="Privacy" />
      {tenant.isPending || traceLevels.isPending ? (
        <Loading>Loading settings…</Loading>
      ) : tenant.isError ? (
        <Failure error={tenant.error} retry={() => void tenant.refetch()} />
      ) : traceLevels.isError ? (
        <Failure error={traceLevels.error} retry={() => void traceLevels.refetch()} />
      ) : traceSetting || credentialMasking || typeof showNetworkAddresses === 'boolean' ? (
        <div className="grid gap-8">
          {traceSetting && <AgentTraces setting={traceSetting} revision={traceLevels.data!.revision} />}
          {credentialMasking && (
            <Section title="Credentials">
              <CredentialMasking setting={credentialMasking} />
            </Section>
          )}
          {typeof showNetworkAddresses === 'boolean' && (
            <NetworkAddresses shown={showNetworkAddresses} retention={tenant.data?.auditRetention} />
          )}
        </div>
      ) : (
        <p className="text-muted-foreground">You do not have access to these settings.</p>
      )}
    </>
  );
}

/** How long the installation keeps audit log entries, whole days or no limit; read-only, since the installation sets it. */
export function retentionText(retention: BrowserAuditRetention) {
  if (!retention.retention) return 'No limit, set for this installation';
  const days = timeSpanDays(retention.retention);
  return `${days} ${days === 1 ? 'day' : 'days'}, set for this installation`;
}

/**
 * Whether people who read the audit log see the network address each change came from: a switch, with a confirmation of the legal basis
 * before it is turned on. Below it, how long the installation keeps the log.
 */
function NetworkAddresses({ shown, retention }: { shown: boolean; retention?: BrowserAuditRetention | null }) {
  const write = useWriteAction('SettingsWrite');
  const scope = useSecurityScope();
  const [confirming, setConfirming] = useState(false);
  const change = useMutation({
    mutationFn: (show: boolean) =>
      scope.run((signal) =>
        responseData(browserChangeNetworkAddresses({ client: scope.client, signal, headers: scope.headers, body: { show } })),
      ),
    onSuccess: () => setConfirming(false),
    onSettled: () => (scope.signal.aborted ? undefined : scope.queries.invalidateQueries({ queryKey: scope.key })),
  });
  const request = (show: boolean) => {
    change.reset();
    if (show) setConfirming(true);
    else change.mutate(false);
  };
  return (
    <Section title="Audit log">
      <SettingRows>
        <SwitchSetting
          name="Show network addresses"
          checked={shown}
          write={write}
          disabled={change.isPending}
          onRequest={request}
          value="People who can read the audit log see the network address each change came from."
        >
          {change.isError && !confirming && <Failure className="my-0" error={change.error} title="The setting was not saved" />}
        </SwitchSetting>
        {retention && <SettingRow name="Kept for" value={retentionText(retention)} />}
      </SettingRows>
      {confirming && (
        <ConfirmDialog
          title="Show network addresses?"
          action="Show addresses"
          pendingAction="Saving…"
          write={write}
          description={<p>Your organization is responsible for having a legal basis to show members’ network addresses.</p>}
          pending={change.isPending}
          error={change.error ?? undefined}
          errorTitle="The setting was not saved"
          onConfirm={() => change.mutate(true)}
          onClose={() => {
            setConfirming(false);
            change.reset();
          }}
        />
      )}
    </Section>
  );
}

/**
 * The AI traces matrix: what members see of their own runs and
 * what administrators see of every run, within the installation's ceiling. Both rows are edited together and saved with Save, against
 * the revision of the workspace's AI settings they were read at.
 */
function AgentTraces({ setting, revision }: { setting: BrowserAgentTracesSetting; revision: string }) {
  const write = useWriteAction();
  const scope = useSecurityScope();
  const allowed = (row: Row, level: BrowserTraceLevel) => allowedLevel(row, level, setting.everyRunAvailable);
  const stored: Levels = { ownRuns: setting.ownRuns, everyRun: setting.everyRun.filter((level) => allowed('everyRun', level)) };
  const [draft, setDraft] = useState<Levels>(stored);
  const [saved, setSaved] = useState(false);
  const wide = useMinWidth(768);
  const mutation = useMutation({
    mutationFn: (levels: Levels) =>
      scope.run((signal) =>
        responseData(
          browserSetAgentTraceLevels({
            client: scope.client,
            signal,
            headers: scope.headers,
            body: { ...levels, expectedRevision: revision },
          }),
        ),
      ),
    // The change moves the revision the other AI settings share and adds an audit entry, so every workspace query is read again.
    onSuccess: () => {
      setSaved(true);
      if (!scope.signal.aborted) void scope.queries.invalidateQueries({ queryKey: scope.key });
    },
  });
  const changed = JSON.stringify(draft) !== JSON.stringify(stored);
  const set = (row: Row, level: BrowserTraceLevel, checked: boolean) => {
    setSaved(false);
    setDraft((previous) => ({ ...previous, [row]: withLevel(previous[row], level, checked).filter((item) => allowed(row, item)) }));
  };
  const submit = (event: FormEvent) => {
    event.preventDefault();
    mutation.mutate(draft);
  };

  const cell = (row: Row, level: BrowserTraceLevel, label: string) => {
    if (row === 'everyRun' && level === 'system_prompt')
      return <span className={cn('whitespace-nowrap text-muted-foreground', wide && 'text-xs')}>AI administrators</span>;
    const available = allowed(row, level);
    const id = `agent-traces-${row}-${level}`;
    const checkbox = (
      <Checkbox
        id={id}
        checked={draft[row].includes(level)}
        disabled={!available || mutation.isPending}
        aria-label={wide ? `${rows.find((item) => item.row === row)!.label}: ${label}` : undefined}
        title={available ? undefined : unavailable}
        onCheckedChange={(checked) => set(row, level, checked === true)}
      />
    );
    // In the table the checkbox sits centred in its cell, with any note below it.
    if (wide)
      return (
        <span className="flex flex-col items-center gap-1 text-center">
          {checkbox}
          {!available && <span className="text-xs text-muted-foreground">{unavailable}</span>}
        </span>
      );
    return (
      <span className="inline-flex items-center gap-2">
        {checkbox}
        <label htmlFor={id} className={available ? undefined : 'text-muted-foreground'}>
          {label}
        </label>
        {!available && <span className="text-xs text-muted-foreground">{unavailable}</span>}
      </span>
    );
  };

  return (
    <Section title="AI traces" description="Choose what people can see about how answers were produced.">
      <form onSubmit={submit} className="grid gap-4">
        {wide ? (
          <div className="overflow-x-auto rounded-lg border bg-card">
            <table className="w-full border-collapse">
              <caption className="sr-only">AI traces</caption>
              <thead className="shadow-[inset_0_-1px_0_var(--border)]">
                <tr>
                  <th scope="col" className="h-8 px-3 text-left text-xs font-medium text-muted-foreground">
                    <span className="sr-only">Traces</span>
                  </th>
                  {columns.map((column) => (
                    <th key={column.level} scope="col" className="h-8 w-36 px-3 text-center text-xs font-medium text-muted-foreground">
                      {column.label}
                    </th>
                  ))}
                </tr>
              </thead>
              <tbody>
                {rows.map((item) => (
                  <tr key={item.row} className="border-t first:border-t-0">
                    <th scope="row" className="px-3 py-2 text-left align-top font-normal">
                      <span className="block font-medium">{item.label}</span>
                      <span className="text-muted-foreground">{item.description}</span>
                    </th>
                    {columns.map((column) => (
                      <td key={column.level} className="px-3 py-2 text-center align-middle">
                        {cell(item.row, column.level, column.label)}
                      </td>
                    ))}
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        ) : (
          rows.map((item) => (
            <fieldset key={item.row} className="grid gap-2">
              <legend className="mb-1 font-medium">{item.label}</legend>
              <p className="text-muted-foreground">{item.description}</p>
              {columns.map((column) => (
                <div key={column.level}>{cell(item.row, column.level, column.label)}</div>
              ))}
            </fieldset>
          ))
        )}
        {draft.everyRun.length > 0 && (
          <p role="status" className="flex items-center gap-2 rounded-lg bg-warning-container px-3 py-2 text-warning">
            <TriangleAlertIcon className="size-4 shrink-0" aria-hidden="true" />
            <span className="text-foreground">
              Your organization is responsible for having a legal basis to review other members’ traces.
            </span>
          </p>
        )}
        <div className="flex flex-wrap items-center gap-3">
          <WriteButton action={write} type="submit" disabled={!changed || mutation.isPending}>
            {mutation.isPending ? 'Saving…' : 'Save'}
          </WriteButton>
          {changed && !mutation.isPending && (
            <Button
              type="button"
              variant="ghost"
              onClick={() => {
                setDraft(stored);
                mutation.reset();
              }}
            >
              Cancel
            </Button>
          )}
          {saved && !changed && <SavedStatus />}
        </div>
        {mutation.isError && <Failure error={mutation.error} title="The setting was not saved" />}
      </form>
    </Section>
  );
}
