import { useId, useMemo, useState, type FormEvent, type ReactNode } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Link, useNavigate } from '@tanstack/react-router';
import {
  AlertTriangleIcon,
  ArchiveIcon,
  CheckCircle2Icon,
  CheckIcon,
  ClockIcon,
  LockIcon,
  Loader2Icon,
  PlayIcon,
  SearchXIcon,
} from 'lucide-react';
import {
  browserChangeDiscoveryRule,
  browserCreateDiscoveryRule,
  browserPreviewDiscoveryRule,
  type BrowserDiscoveryEntryOutcome,
  type BrowserDiscoveryRule,
  type BrowserDiscoveryRuleEntry,
  type BrowserDiscoveryRulePreview,
  type BrowserForgeConnection,
} from '../../api/generated';
import { responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { offered, useWriteAction } from '../../app/writeAction';
import { WriteButton } from '../../components/corfedo/WriteButton';
import { Failure, Loading, PageTitle, Section } from '../../components/Primitives';
import { DataTable } from '../../components/corfedo/DataTable';
import { SavedStatus } from '../../components/corfedo/SettingRows';
import { SegmentedControl } from '../../components/corfedo/SegmentedControl';
import { Field } from '../connect/ApiKeyForm';
import { host, kindInfo } from './kinds';
import { count, dateTime, listLines, maximumListedRepositories, maximumPatterns, outcomeLabel, selection } from './model';
import { DeleteRule } from './DeleteRule';
import { ActivityTable, SyncProgress, useSyncRequest } from './parts';
import { refreshSources, connectionQuery, entriesQuery, rulesQuery } from './queries';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Checkbox } from '@/components/ui/checkbox';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { RadioGroup, RadioGroupItem } from '@/components/ui/radio-group';
import { Textarea } from '@/components/ui/textarea';
import { NotFound } from '../../components/corfedo/NotFound';

type Mode = 'all' | 'owner' | 'list';
const modeOf = (rule?: BrowserDiscoveryRule): Mode =>
  !rule ? 'all' : rule.listedRepositories != null ? 'list' : rule.owner ? 'owner' : 'all';

/** A rule of one connection: `ruleId` absent creates one. */
export function RulePage({ connectionId, ruleId }: { connectionId: string; ruleId?: string }) {
  const scope = useSecurityScope();
  const connection = useQuery(connectionQuery(scope, connectionId));
  const rules = useQuery(rulesQuery(scope));
  const rule = ruleId ? rules.data?.find((item) => item.ruleId === ruleId && item.forgeConnectionId === connectionId) : undefined;
  const listed = rule?.listedRepositories != null;
  const entries = useQuery({ ...entriesQuery(scope, ruleId ?? ''), enabled: listed });
  const trail = (
    <>
      <Link to="/settings/sources" className="hover:underline">
        Sources
      </Link>
      <span aria-hidden="true"> / </span>
      {connection.data && (
        <Link to="/settings/sources/$connectionId" params={{ connectionId }} className="hover:underline">
          {connection.data.name}
        </Link>
      )}
    </>
  );
  const title = ruleId ? (rule?.name ?? 'Discovery rule') : 'Add discovery rule';
  const failed = connection.error ?? rules.error ?? entries.error;
  if (failed)
    return (
      <>
        <PageTitle title={title} trail={trail} />
        <Failure
          error={failed}
          retry={() => {
            void connection.refetch();
            void rules.refetch();
            if (listed) void entries.refetch();
          }}
        />
      </>
    );
  // A rule created on another page is in the cache only after the refetch its save started.
  if (!connection.data || rules.isPending || (ruleId && !rule && rules.isFetching) || (listed && entries.isPending))
    return (
      <>
        <PageTitle title={title} trail={trail} />
        <Loading>Loading rule…</Loading>
      </>
    );
  if (ruleId && !rule)
    return (
      <NotFound
        title="Rule not found"
        action={
          <Link to="/settings/sources/$connectionId" params={{ connectionId }}>
            Back to {connection.data.name}
          </Link>
        }
      >
        It doesn’t exist or was deleted.
      </NotFound>
    );
  return <Rule key={ruleId ?? 'new'} connection={connection.data} rule={rule} entries={entries.data} title={title} trail={trail} />;
}

function Rule({
  connection,
  rule,
  entries,
  title,
  trail,
}: {
  connection: BrowserForgeConnection;
  rule?: BrowserDiscoveryRule;
  entries?: BrowserDiscoveryRuleEntry[];
  title: string;
  trail: ReactNode;
}) {
  const scope = useSecurityScope();
  const navigate = useNavigate();
  const write = useWriteAction('SourcesWrite');
  const writable = offered(write);
  const sync = useSyncRequest(connection.forgeConnectionId);
  const [deleting, setDeleting] = useState(false);
  const connectionId = connection.forgeConnectionId;
  const runnable = writable && !!rule?.enabled && connection.enabled;
  return (
    <div className="max-w-5xl">
      <PageTitle
        title={title}
        page={`${title} · Sources`}
        trail={trail}
        actions={
          runnable && (
            <WriteButton action={write} disabled={sync.isPending} onClick={() => sync.mutate({ kind: 'Discovery', ruleId: rule!.ruleId })}>
              <PlayIcon aria-hidden="true" />
              Run now
            </WriteButton>
          )
        }
      >
        {rule && selection(rule)}
      </PageTitle>
      {rule && (
        <div className="mb-6 empty:hidden">
          <SyncProgress filter={{ ruleId: rule.ruleId }} request={sync} />
        </div>
      )}
      <RuleForm
        connection={connection}
        rule={rule}
        entries={entries}
        writable={writable}
        onCreated={(created) =>
          void navigate({
            to: '/settings/sources/$connectionId/rules/$ruleId',
            params: { connectionId, ruleId: created.ruleId },
            replace: true,
          })
        }
      />
      {rule && entries && (
        <Section title="Repositories" className="mt-8">
          <Entries entries={entries} />
        </Section>
      )}
      {rule && (
        <Section title="Activity" className="mt-8">
          <ActivityTable filter={{ ruleId: rule.ruleId }} connectionId={connectionId} ruleNames={new Set([rule.ruleId])} />
        </Section>
      )}
      {rule && writable && (
        <Section
          title="Delete rule"
          className="border-t pt-6"
          description="Removes the rule with its runs and repository links. Repositories it added stay in the workspace."
        >
          <Button variant="destructive" className="w-fit" onClick={() => setDeleting(true)}>
            Delete rule
          </Button>
        </Section>
      )}
      {deleting && rule && (
        <DeleteRule
          rule={rule}
          onClose={() => setDeleting(false)}
          onDeleted={() => void navigate({ to: '/settings/sources/$connectionId/rules', params: { connectionId }, replace: true })}
        />
      )}
    </div>
  );
}

function RuleForm({
  connection,
  rule,
  entries,
  writable,
  onCreated,
}: {
  connection: BrowserForgeConnection;
  rule?: BrowserDiscoveryRule;
  entries?: BrowserDiscoveryRuleEntry[];
  writable: boolean;
  onCreated: (rule: BrowserDiscoveryRule) => void;
}) {
  const write = useWriteAction('SourcesWrite');
  const scope = useSecurityScope();
  const id = useId();
  const info = kindInfo(connection.credentialKind);
  const [name, setName] = useState(rule?.name ?? '');
  const [mode, setMode] = useState<Mode>(modeOf(rule));
  const [owner, setOwner] = useState(rule?.owner ?? '');
  const [text, setText] = useState(entries?.map((entry) => entry.repository).join('\n') ?? '');
  const [includeText, setIncludeText] = useState(rule?.include.join('\n') ?? '');
  const [excludeText, setExcludeText] = useState(rule?.exclude.join('\n') ?? '');
  const [includeArchived, setIncludeArchived] = useState(rule?.includeArchived ?? false);
  const [enabled, setEnabled] = useState(rule?.enabled ?? true);
  const [indexAutomatically, setIndexAutomatically] = useState(rule?.indexAutomatically ?? false);
  const [attempted, setAttempted] = useState(false);
  const [saved, setSaved] = useState(false);
  const [preview, setPreview] = useState<BrowserDiscoveryRulePreview | null>(null);
  const lines = useMemo(() => listLines(text), [text]);
  const include = useMemo(() => (mode === 'list' ? [] : listLines(includeText)), [mode, includeText]);
  const exclude = useMemo(() => (mode === 'list' ? [] : listLines(excludeText)), [mode, excludeText]);
  const errors = {
    name: name.trim() ? undefined : 'Enter a name.',
    owner: mode === 'owner' && !owner.trim() ? 'Enter an owner.' : undefined,
    list:
      mode !== 'list'
        ? undefined
        : lines.length === 0
          ? 'Paste at least one repository.'
          : lines.length > maximumListedRepositories
            ? `A list holds at most ${maximumListedRepositories.toLocaleString('en-US')} repositories.`
            : undefined,
    include: include.length > maximumPatterns ? `Include holds at most ${maximumPatterns} patterns.` : undefined,
    exclude: exclude.length > maximumPatterns ? `Exclude holds at most ${maximumPatterns} patterns.` : undefined,
  };
  const show = (message?: string) => (attempted ? message : undefined);
  const save = useMutation({
    mutationFn: () => {
      const body = {
        forgeConnectionId: connection.forgeConnectionId,
        name: name.trim(),
        owner: mode === 'owner' ? owner.trim() : null,
        repositories: mode === 'list' ? lines : null,
        include,
        exclude,
        includeArchived,
        enabled,
        indexAutomatically,
      };
      return scope.run((signal) =>
        responseData(
          rule
            ? browserChangeDiscoveryRule({
                client: scope.client,
                signal,
                headers: scope.headers,
                path: { ruleId: rule.ruleId },
                body: { ...body, expectedRevision: rule.revision },
              })
            : browserCreateDiscoveryRule({
                client: scope.client,
                signal,
                headers: scope.headers,
                body: { ...body, expectedRevision: '0' },
              }),
        ),
      );
    },
    onSuccess: (result) => {
      refreshSources(scope);
      if (rule) setSaved(true);
      else onCreated(result);
    },
  });
  const previewing = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserPreviewDiscoveryRule({
            client: scope.client,
            signal,
            headers: scope.headers,
            body: {
              forgeConnectionId: connection.forgeConnectionId,
              owner: mode === 'owner' ? owner.trim() : null,
              include,
              exclude,
              includeArchived,
            },
          }),
        ),
      ),
    onSuccess: setPreview,
  });
  const submit = (event: FormEvent) => {
    event.preventDefault();
    setAttempted(true);
    setSaved(false);
    if (Object.values(errors).some(Boolean)) return;
    // The saved list is the text the administrator sees, so the line numbers of invalid lines match the text area.
    if (mode === 'list') setText(lines.join('\n'));
    else {
      setIncludeText(include.join('\n'));
      setExcludeText(exclude.join('\n'));
    }
    save.mutate();
  };
  const reset = () => {
    setPreview(null);
    setSaved(false);
  };
  return (
    <form noValidate onSubmit={submit} aria-busy={save.isPending} className="grid max-w-3xl gap-4">
      <fieldset disabled={!writable} className="grid gap-4">
        <Field id={`${id}-name`} label="Name" error={show(errors.name)}>
          <Input
            id={`${id}-name`}
            value={name}
            onChange={(event) => {
              setName(event.target.value);
              setSaved(false);
            }}
            maxLength={200}
            autoComplete="off"
            aria-invalid={!!show(errors.name)}
            className="max-w-[20rem]"
          />
        </Field>
        <div role="group" aria-labelledby={`${id}-mode`} className="grid gap-2">
          <span id={`${id}-mode`} className="font-medium">
            Selects
          </span>
          <RadioGroup
            value={mode}
            onValueChange={(value) => {
              setMode(value as Mode);
              reset();
            }}
            className="gap-2"
          >
            <Choice value="all" label="All repositories the credential can access" />
            <Choice value="owner" label="Repositories of one owner" />
            <Choice value="list" label="A list of repositories" />
          </RadioGroup>
        </div>
        {mode === 'owner' && (
          <Field
            id={`${id}-owner`}
            label="Owner"
            hint={`${info.owner.hint} Includes public repositories the credential can read.`}
            error={show(errors.owner)}
          >
            <Input
              id={`${id}-owner`}
              value={owner}
              onChange={(event) => {
                setOwner(event.target.value);
                reset();
              }}
              maxLength={256}
              autoComplete="off"
              spellCheck={false}
              placeholder={info.owner.placeholder}
              aria-invalid={!!show(errors.owner)}
              aria-describedby={`${id}-owner-hint`}
              className="max-w-[20rem] font-mono"
            />
          </Field>
        )}
        {mode !== 'list' && (
          <>
            <Patterns
              id={`${id}-include`}
              label="Include"
              text={includeText}
              count={include.length}
              error={show(errors.include)}
              hint={`${id}-patterns-hint`}
              onChange={(value) => {
                setIncludeText(value);
                reset();
              }}
              placeholder={'acme/api-*\nacme/web'}
            />
            <Patterns
              id={`${id}-exclude`}
              label="Exclude"
              text={excludeText}
              count={exclude.length}
              error={show(errors.exclude)}
              hint={`${id}-patterns-hint`}
              onChange={(value) => {
                setExcludeText(value);
                reset();
              }}
              placeholder={'*-archive\n*/sandbox-?'}
            />
            <p id={`${id}-patterns-hint`} className="-mt-2 max-w-xl text-muted-foreground">
              One pattern per line, matched against the whole name such as acme/billing. <code className="font-mono text-code">*</code>{' '}
              matches any characters including <code className="font-mono text-code">/</code>,{' '}
              <code className="font-mono text-code">?</code> one character. Leave Include empty to keep every repository.
            </p>
          </>
        )}
        {mode === 'list' && (
          <div className="grid gap-1.5">
            <div className="flex max-w-[40rem] items-end justify-between gap-3">
              <Label htmlFor={`${id}-list`}>Repositories</Label>
              <span
                className={
                  lines.length > maximumListedRepositories ? 'text-xs text-danger tabular' : 'text-xs text-muted-foreground tabular'
                }
                aria-live="polite"
              >
                {lines.length.toLocaleString('en-US')} of {maximumListedRepositories.toLocaleString('en-US')}
              </span>
            </div>
            <Textarea
              id={`${id}-list`}
              value={text}
              onChange={(event) => {
                setText(event.target.value);
                setSaved(false);
              }}
              rows={12}
              spellCheck={false}
              wrap="off"
              placeholder={`acme/billing\n${host(connection.forgeOrigin)}/acme/checkout\nhttps://${host(connection.forgeOrigin)}/acme/payments.git`}
              aria-invalid={!!show(errors.list)}
              aria-describedby={`${id}-list-hint`}
              className="max-h-[32rem] max-w-[40rem] font-mono text-code field-sizing-fixed aria-invalid:border-danger"
            />
            <p id={`${id}-list-hint`} className="max-w-xl text-muted-foreground">
              One per line: a name, or a link on {host(connection.forgeOrigin)}. Blank lines are removed when you save.
            </p>
            {show(errors.list) && (
              <p role="alert" className="text-danger">
                {errors.list}
              </p>
            )}
          </div>
        )}
        <label className="flex w-fit cursor-pointer items-center gap-2.5">
          <Checkbox
            checked={includeArchived}
            onCheckedChange={(checked) => {
              setIncludeArchived(checked === true);
              reset();
            }}
          />
          Include archived repositories
        </label>
        <div className="grid gap-1">
          <label className="flex w-fit cursor-pointer items-center gap-2.5">
            <Checkbox
              checked={indexAutomatically}
              aria-describedby={`${id}-automatic-hint`}
              onCheckedChange={(checked) => {
                setIndexAutomatically(checked === true);
                setSaved(false);
              }}
            />
            Index new repositories automatically
          </label>
          <p id={`${id}-automatic-hint`} className="ml-6.5 max-w-xl text-muted-foreground">
            {indexAutomatically && rule && !rule.indexAutomatically && Number(rule.neverIndexedRepositories) > 0
              ? `Saving indexes ${count(rule.neverIndexedRepositories)} ${Number(rule.neverIndexedRepositories) === 1 ? 'repository' : 'repositories'} this rule links that ${Number(rule.neverIndexedRepositories) === 1 ? 'has' : 'have'} never been indexed.`
              : 'Repositories this rule links are indexed without choosing Index now. Repositories already indexed stay up to date either way.'}
          </p>
        </div>
        <label className="flex w-fit cursor-pointer items-center gap-2.5">
          <Checkbox
            checked={enabled}
            onCheckedChange={(checked) => {
              setEnabled(checked === true);
              setSaved(false);
            }}
          />
          Enabled
        </label>
      </fieldset>
      {save.isError && <Failure className="my-0" error={save.error} title="The rule was not saved" />}
      {previewing.isError && <Failure className="my-0" error={previewing.error} title="The preview did not load" />}
      {writable && (
        <div className="flex flex-wrap items-center gap-2">
          <WriteButton action={write} type="submit" disabled={save.isPending}>
            {save.isPending && <Loader2Icon className="animate-spin" aria-hidden="true" />}
            {rule ? 'Save rule' : 'Add rule'}
          </WriteButton>
          {mode !== 'list' && (
            <WriteButton
              action={write}
              type="button"
              variant="outline"
              disabled={previewing.isPending || (mode === 'owner' && !owner.trim())}
              onClick={() => previewing.mutate()}
            >
              {previewing.isPending && <Loader2Icon className="animate-spin" aria-hidden="true" />}Preview
            </WriteButton>
          )}
          {!rule && (
            <Button asChild variant="ghost">
              <Link to="/settings/sources/$connectionId/rules" params={{ connectionId: connection.forgeConnectionId }}>
                Cancel
              </Link>
            </Button>
          )}
          {saved && <SavedStatus />}
        </div>
      )}
      {preview && mode !== 'list' && <Preview preview={preview} />}
    </form>
  );
}

function Patterns({
  id,
  label,
  text,
  count,
  error,
  hint,
  placeholder,
  onChange,
}: {
  id: string;
  label: string;
  text: string;
  count: number;
  error?: string;
  hint: string;
  placeholder: string;
  onChange: (value: string) => void;
}) {
  return (
    <div className="grid gap-1.5">
      <div className="flex max-w-[28rem] items-end justify-between gap-3">
        <Label htmlFor={id}>{label}</Label>
        <span
          className={count > maximumPatterns ? 'text-xs text-danger tabular' : 'text-xs text-muted-foreground tabular'}
          aria-live="polite"
        >
          {count} of {maximumPatterns}
        </span>
      </div>
      <Textarea
        id={id}
        value={text}
        onChange={(event) => onChange(event.target.value)}
        rows={3}
        spellCheck={false}
        wrap="off"
        placeholder={placeholder}
        aria-invalid={!!error}
        aria-describedby={hint}
        className="max-w-[28rem] font-mono text-code field-sizing-fixed aria-invalid:border-danger"
      />
      {error && (
        <p role="alert" className="text-danger">
          {error}
        </p>
      )}
    </div>
  );
}

function Choice({ value, label }: { value: Mode; label: string }) {
  return (
    <label className="flex w-fit cursor-pointer items-center gap-2.5">
      <RadioGroupItem value={value} />
      {label}
    </label>
  );
}

function Preview({ preview }: { preview: BrowserDiscoveryRulePreview }) {
  if (preview.repositories.length === 0)
    return (
      <p role="status" className="text-muted-foreground">
        No repositories match on the first page.
      </p>
    );
  return (
    <section aria-label="Preview" className="grid gap-2">
      <p role="status" className="text-muted-foreground">
        {preview.more
          ? `First ${preview.repositories.length} matches. More repositories match.`
          : `${preview.repositories.length} ${preview.repositories.length === 1 ? 'repository matches' : 'repositories match'}.`}
      </p>
      <ul className="surface-group max-h-80 divide-y divide-hairline overflow-y-auto">
        {preview.repositories.map((repository) => (
          <li key={repository.name} className="flex flex-wrap items-center gap-2 px-3 py-2">
            <span className="min-w-0 flex-1 truncate font-mono text-code">{repository.name}</span>
            {!repository.public && (
              <Badge variant="outline">
                <LockIcon />
                Private
              </Badge>
            )}
            {repository.fork && <Badge variant="outline">Fork</Badge>}
            {repository.archived && (
              <Badge variant="outline">
                <ArchiveIcon />
                Archived
              </Badge>
            )}
          </li>
        ))}
      </ul>
    </section>
  );
}

function OutcomeBadge({ outcome }: { outcome?: BrowserDiscoveryEntryOutcome | null }) {
  switch (outcome) {
    case 'Added':
      return (
        <Badge variant="success">
          <CheckCircle2Icon />
          {outcomeLabel.Added}
        </Badge>
      );
    case 'AlreadyPresent':
      return (
        <Badge variant="success">
          <CheckIcon />
          {outcomeLabel.AlreadyPresent}
        </Badge>
      );
    case 'NotFound':
      return (
        <Badge variant="warning">
          <SearchXIcon />
          {outcomeLabel.NotFound}
        </Badge>
      );
    case 'NoAccess':
      return (
        <Badge variant="danger">
          <LockIcon />
          {outcomeLabel.NoAccess}
        </Badge>
      );
    case 'Excluded':
      return (
        <Badge>
          <ArchiveIcon />
          {outcomeLabel.Excluded}
        </Badge>
      );
    // The forge's answer could not be read, so whether the repository still exists is unknown.
    case 'InvalidResponse':
      return (
        <Badge variant="danger">
          <AlertTriangleIcon />
          {outcomeLabel.InvalidResponse}
        </Badge>
      );
    default:
      return (
        <Badge variant="outline">
          <ClockIcon />
          Not checked yet
        </Badge>
      );
  }
}

const linked = (entry: BrowserDiscoveryRuleEntry) => entry.outcome === 'Added' || entry.outcome === 'AlreadyPresent';

/** A list rule's entries in saved order with the outcome of the latest run that checked each. */
function Entries({ entries }: { entries: BrowserDiscoveryRuleEntry[] }) {
  const [filter, setFilter] = useState<'all' | 'problems'>('all');
  const tally = (outcome: BrowserDiscoveryEntryOutcome) => entries.filter((entry) => entry.outcome === outcome).length;
  const unchecked = entries.filter((entry) => !entry.outcome).length;
  const problems = entries.filter((entry) => entry.outcome && !linked(entry));
  const shown = filter === 'all' ? entries : problems;
  const summary = [
    `${count(entries.filter(linked).length)} linked`,
    `${count(tally('NotFound'))} not found`,
    `${count(tally('NoAccess'))} no access`,
    `${count(tally('Excluded'))} excluded`,
    ...(tally('InvalidResponse') ? [`${count(tally('InvalidResponse'))} could not be checked`] : []),
    ...(unchecked ? [`${count(unchecked)} not checked yet`] : []),
  ].join(' · ');
  return (
    <div className="grid gap-3">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <p className="text-muted-foreground tabular">{summary}</p>
        <SegmentedControl
          label="Entries"
          value={filter}
          onValueChange={setFilter}
          options={[
            { value: 'all', label: `All ${entries.length.toLocaleString('en-US')}` },
            { value: 'problems', label: `Needs review ${problems.length.toLocaleString('en-US')}` },
          ]}
        />
      </div>
      {shown.length === 0 ? (
        <p className="text-muted-foreground">
          {filter === 'problems' ? 'Every checked repository is linked.' : 'This list has no repositories.'}
        </p>
      ) : (
        <DataTable
          caption="Listed repositories"
          bounded
          rows={shown}
          rowKey={(entry) => entry.repository}
          empty={null}
          columns={[
            {
              header: 'Repository',
              type: 'mono',
              primary: true,
              wrap: true,
              cell: (entry) => <span className="break-all">{entry.repository}</span>,
            },
            { header: 'Outcome', cell: (entry) => <OutcomeBadge outcome={entry.outcome} /> },
            { header: 'Checked', type: 'date', narrow: 'hide', cell: (entry) => dateTime(entry.checkedAt) ?? '—' },
          ]}
        />
      )}
    </div>
  );
}
