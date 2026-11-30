import { Fragment, useEffect, useId, useState, type ReactNode } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Link, useNavigate } from '@tanstack/react-router';
import { CheckCircle2Icon, EllipsisIcon, XCircleIcon } from 'lucide-react';
import {
  browserActivateSignInConnection,
  browserChangeSignInConnection,
  browserDisableSignInConnection,
  browserRemoveSignInConnection,
  browserRotateSignInSecret,
  type BrowserGroupsError,
  type BrowserSignInConfiguration,
  type BrowserSignInConnection,
  type BrowserSignInTest,
} from '../../api/generated';
import { responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { offered, useWriteAction } from '../../app/writeAction';
import { WriteButton } from '../../components/corfedo/WriteButton';
import { forgetReturnedSignIn, returnedSignIn, type SignInFailureReason } from '../../app/tenants';
import { Callout, Failure, Loading, PageTitle, Section, routeTab, routeTabs } from '../../components/Primitives';
import {
  SectionChange,
  SettingDialog,
  SettingRow,
  SettingRows,
  useSettingDialog,
  type SettingDialogClose,
} from '../../components/corfedo/SettingRows';
import { SetupStep } from '../../components/corfedo/SetupSteps';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { useDialog } from '../../components/corfedo/dialogs';
import { formatDateTime } from '../../lib/time';
import { Field } from '../connect/ApiKeyForm';
import { Callback, ConnectionForm, TestSignInFailure, WhoCanJoin } from '../setup/ConnectionForm';
import { configurationOf, draftOf, templates, type ConnectionDraft } from '../setup/templates';
import { SignInIcon } from './NewConnectionPage';
import { Provisioning } from './Provisioning';
import { RecoveryText } from './SignInPage';
import { refreshSignIn, signInKeys, startTest, stateLabels, stateVariant, signInConnectionQuery, signInConnectionsQuery } from './queries';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuTrigger } from '@/components/ui/dropdown-menu';
import { Input } from '@/components/ui/input';
import { cn } from '@/lib/utils';

const trail = (
  <Link to="/settings/sign-in" className="hover:underline">
    Sign-in
  </Link>
);

/** The connection's views: its sign-in configuration, and provisioning through its SCIM directory. */
export type ConnectionView = 'connection' | 'provisioning';

export function ConnectionPage({ connectionId, view = 'connection' }: { connectionId: string; view?: ConnectionView }) {
  const scope = useSecurityScope();
  const query = useQuery(signInConnectionQuery(scope, connectionId));
  // A test sign-in that did not complete returns to this page with its reason, shown on this visit only.
  const [failure] = useState(() => {
    const returned = returnedSignIn();
    return returned.path.split(/[?#]/)[0] === `/settings/sign-in/${connectionId}` ? returned.reason : undefined;
  });
  useEffect(forgetReturnedSignIn, []);
  if (query.isPending)
    return (
      <>
        <PageTitle title="Sign-in connection" trail={trail} />
        <Loading>Loading connection…</Loading>
      </>
    );
  if (query.isError)
    return (
      <>
        <PageTitle title="Sign-in connection" trail={trail} />
        <Failure error={query.error} retry={() => void query.refetch()} />
      </>
    );
  return <Connection entry={query.data} failure={view === 'connection' ? failure : undefined} view={view} />;
}

type Panel = 'edit' | 'secret' | 'disable' | 'remove' | 'activate';

function Connection({ entry, failure, view }: { entry: BrowserSignInConnection; failure?: SignInFailureReason; view: ConnectionView }) {
  const scope = useSecurityScope();
  const write = useWriteAction('SignInWrite');
  const writable = offered(write) && !entry.connection.managed;
  const { connection, candidate, working, lastTest } = entry;
  const dialog = useDialog<Panel>();
  const { shown: panel, close } = dialog;
  const path = { connectionId: connection.connectionId };
  const refresh = () => refreshSignIn(scope);
  const activate = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserActivateSignInConnection({
            client: scope.client,
            signal,
            headers: scope.headers,
            path,
            body: { expectedRevision: connection.revision },
          }),
        ),
      ),
    onSettled: refresh,
  });
  const tested = candidate && lastTest?.revision === candidate.revision ? lastTest : undefined;
  const activatable = candidate ? tested !== undefined : connection.state === 'Disabled';
  const testFailure = failure && (
    <TestSignInFailure
      reason={failure}
      attempt="test"
      retry={writable && candidate ? () => startTest(connection.connectionId) : undefined}
    />
  );
  const onActivate = () => (entry.identityMigration && candidate ? dialog.open('activate') : activate.mutate());
  // A connection nobody signs in through yet shows its next steps as the page, instead of header actions and a callout.
  const fresh = !!candidate && (connection.state === 'Draft' || connection.state === 'Tested');
  const activateLabel = !candidate ? 'Enable' : 'Activate changes';
  const activateError = activate.isError && panel !== 'activate' && (
    <Failure className="my-0" error={activate.error} title="The connection was not activated" />
  );
  const testButton = (primary: boolean) => (
    <WriteButton action={write} variant={primary ? 'default' : 'outline'} onClick={() => startTest(connection.connectionId)}>
      {tested ? 'Test sign-in again' : 'Test sign-in'}
    </WriteButton>
  );
  const editing = panel === 'edit' && (candidate ?? working);
  const label = templates[connection.template].label;
  return (
    <div className="max-w-3xl">
      <PageTitle
        title={connection.name}
        page={`${connection.name} · Sign-in`}
        trail={trail}
        icon={<SignInIcon template={connection.template} />}
        badges={
          <>
            <Badge variant={stateVariant(connection.state)}>{stateLabels[connection.state]}</Badge>
            {candidate && !fresh && <Badge>Unactivated changes</Badge>}
            {connection.managed && <Badge variant="outline">Managed by deployment</Badge>}
          </>
        }
        actions={
          writable && (
            <>
              {candidate && !fresh && testButton(!tested)}
              {!fresh && (candidate || connection.state === 'Disabled') && (
                <WriteButton
                  action={write}
                  variant={tested || !candidate ? 'default' : 'outline'}
                  disabled={!activatable || activate.isPending}
                  onClick={onActivate}
                >
                  {activate.isPending ? 'Activating…' : activateLabel}
                </WriteButton>
              )}
              <DropdownMenu>
                <DropdownMenuTrigger asChild>
                  <Button variant="ghost" size="icon" aria-label={`More actions for ${connection.name}`}>
                    <EllipsisIcon />
                  </Button>
                </DropdownMenuTrigger>
                <DropdownMenuContent align="end" onCloseAutoFocus={dialog.menuClosed}>
                  <DropdownMenuItem onSelect={() => dialog.open('edit')}>Edit</DropdownMenuItem>
                  <DropdownMenuItem onSelect={() => dialog.choose('secret')}>Replace client secret</DropdownMenuItem>
                  {connection.state === 'Enabled' && (
                    <DropdownMenuItem variant="destructive" onSelect={() => dialog.choose('disable')}>
                      Disable
                    </DropdownMenuItem>
                  )}
                </DropdownMenuContent>
              </DropdownMenu>
            </>
          )
        }
      >
        <span className="inline-flex flex-wrap items-center gap-x-2 gap-y-1">
          <span className="break-all font-mono text-code">{connection.issuer}</span>
          {connection.allowed && (
            <>
              <span aria-hidden="true">·</span>
              {connection.preferred ? 'Offered first on the sign-in page' : 'Allowed for members'}
            </>
          )}
        </span>
      </PageTitle>
      {!fresh && !editing && (
        <nav aria-label="Connection" className={cn(routeTabs, '-mt-2 mb-6')}>
          <Link to="/settings/sign-in/$connectionId" params={path} activeOptions={{ exact: true }} className={routeTab}>
            Sign-in
          </Link>
          <Link to="/settings/sign-in/$connectionId/provisioning" params={path} className={routeTab}>
            Provisioning
          </Link>
        </nav>
      )}
      {editing ? (
        <EditPanel entry={entry} configuration={(candidate ?? working)!.configuration} onClose={close} />
      ) : !fresh && view === 'provisioning' ? (
        <Provisioning entry={entry} />
      ) : fresh ? (
        <div className="grid gap-8">
          <p role="status" className="flex items-center gap-2">
            <CheckCircle2Icon className="size-4 shrink-0 text-success" aria-hidden="true" />
            <span>
              <strong className="font-semibold">Draft saved.</strong>{' '}
              <span className="text-muted-foreground">Nobody can sign in through it yet.</span>
            </span>
          </p>
          <SetupStep number={1} title="Register the redirect URI">
            <Callback url={entry.callbackUrl} template={connection.template} />
          </SetupStep>
          <SetupStep
            number={2}
            title="Test a sign-in"
            description={`Sign in through ${connection.name} with your own account. The result shows whether you would be admitted and keep administrator access.`}
          >
            {testFailure}
            {lastTest && <TestResult test={lastTest} entry={entry} />}
            {writable && <div>{testButton(!tested)}</div>}
          </SetupStep>
          <SetupStep number={3} title="Activate">
            {activateError}
            <div className="flex flex-wrap items-center gap-x-4 gap-y-2">
              {writable && (
                <WriteButton
                  action={write}
                  variant={tested ? 'default' : 'outline'}
                  disabled={!activatable || activate.isPending}
                  onClick={onActivate}
                  aria-describedby={tested ? undefined : 'sign-in-activate-reason'}
                >
                  {activate.isPending ? 'Activating…' : 'Activate'}
                </WriteButton>
              )}
              {!tested && (
                <p id="sign-in-activate-reason" className="text-muted-foreground">
                  Available once a test sign-in of this configuration passes.
                </p>
              )}
            </div>
          </SetupStep>
          <div className="border-t pt-8">
            <WhoCanJoinSection entry={entry} writable={writable} />
          </div>
          <Section title="Configuration" className="mb-0">
            <ConfigurationRows candidate={candidate?.configuration} />
          </Section>
          {writable && <RemoveSection entry={entry} onRemove={() => dialog.open('remove')} />}
        </div>
      ) : (
        <>
          <div className="grid gap-4 empty:hidden">
            <Lifecycle entry={entry} tested={tested} />
            {!(lastTest && candidate) && testFailure}
            {activateError}
          </div>
          {lastTest && candidate && (
            <Section title="Last test sign-in" className="mt-8">
              <div className="grid gap-4">
                {testFailure}
                <TestResult test={lastTest} entry={entry} />
              </div>
            </Section>
          )}
          <div className="mt-8">
            <WhoCanJoinSection entry={entry} writable={writable} />
          </div>
          <Section title="Provider registration" className="mt-8">
            <Callback url={entry.callbackUrl} template={connection.template} />
          </Section>
          <Section
            title="Configuration"
            className="mt-8"
            description={
              candidate && working ? 'Sign-in uses the configuration in use until the pending changes are activated.' : undefined
            }
          >
            <ConfigurationRows working={working?.configuration} candidate={candidate?.configuration} />
          </Section>
          {writable && connection.state === 'Enabled' && <DisableSection entry={entry} onDisable={() => dialog.open('disable')} />}
          {writable && <RemoveSection entry={entry} onRemove={() => dialog.open('remove')} className="mt-8" />}
        </>
      )}
      {panel === 'secret' && <ReplaceSecret entry={entry} onClose={close} />}
      {panel === 'disable' && <DisableConnection entry={entry} onClose={close} />}
      {panel === 'remove' && <RemoveConnection entry={entry} onClose={close} />}
      {panel === 'activate' && tested && (
        <ActivateMigration entry={entry} test={tested} onClose={close} activate={() => activate.mutateAsync()} />
      )}
    </div>
  );
}

/** The condition that needs action on a connection people already sign in through, or that the deployment manages it. */
function Lifecycle({ entry, tested }: { entry: BrowserSignInConnection; tested?: BrowserSignInTest }) {
  const { connection, candidate } = entry;
  if (connection.managed)
    return (
      <Callout tone="info">
        The deployment manages this connection. Change it in the deployment’s connections file and apply it with{' '}
        <code className="font-mono text-code">connections apply</code>.
      </Callout>
    );
  if (!candidate)
    return connection.state === 'Disabled' ? (
      <Callout tone="warning">Nobody can sign in through this connection until it is enabled.</Callout>
    ) : null;
  return (
    <Callout tone="info" title="Your current sign-in configuration remains active until you activate these changes.">
      <span className="text-muted-foreground">
        {tested
          ? 'The test sign-in passed. Activate them to use them for sign-in.'
          : 'Test a sign-in first. Activate becomes available when it passes.'}
        {entry.identityMigration &&
          ' The changes alter who a sign-in identifies, so activating ends this connection’s sessions and signed-in clients.'}
      </span>
    </Callout>
  );
}

/** Who can join as a sentence, with claims and values in code type. */
function admissionText(configuration: BrowserSignInConfiguration): ReactNode {
  const conditions = configuration.conditions ?? [];
  if (conditions.length === 0) return 'Anyone authenticated by this provider';
  return (
    <>
      Only people whose{' '}
      {conditions.map((condition, index) => (
        <Fragment key={index}>
          {index > 0 && ' and whose '}
          <code className="font-mono text-code">{condition.claim}</code> claim {condition.kind === 'Equals' ? 'equals' : 'contains'}{' '}
          <code className="break-all font-mono text-code">{condition.value}</code>
        </Fragment>
      ))}
    </>
  );
}

const conditionsKey = (configuration: BrowserSignInConfiguration) => JSON.stringify(configuration.conditions ?? []);

/**
 * Who can join: the conditions in use and, when pending changes alter them, the conditions after activation. Change edits them in a dialog;
 * on a connection people sign in through, the saved conditions wait for a test sign-in and activation like every other change.
 */
function WhoCanJoinSection({ entry, writable }: { entry: BrowserSignInConnection; writable: boolean }) {
  const { candidate, working } = entry;
  const current = (candidate ?? working)!.configuration;
  const change = useSettingDialog();
  const before = working?.configuration,
    after = candidate?.configuration;
  return (
    <section className="grid gap-3">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <h2 className="text-base font-semibold">Who can join</h2>
        {writable && <SectionChange change={change} label="Change who can join" />}
      </div>
      {change.open && <WhoCanJoinDialog entry={entry} current={current} onClose={change.close} />}
      {before && after && conditionsKey(before) !== conditionsKey(after) ? (
        <SettingRows>
          <SettingRow name="Active" value={<span className="text-foreground">{admissionText(before)}</span>} />
          <SettingRow name="After activation" value={<span className="text-foreground">{admissionText(after)}</span>} />
        </SettingRows>
      ) : (
        <p>{admissionText(current)}. They become members of this workspace.</p>
      )}
    </section>
  );
}

function WhoCanJoinDialog({
  entry,
  current,
  onClose,
}: {
  entry: BrowserSignInConnection;
  current: BrowserSignInConfiguration;
  onClose: SettingDialogClose;
}) {
  const write = useWriteAction('SignInWrite');
  const scope = useSecurityScope();
  const { connection } = entry;
  const [draft, setDraft] = useState(() => draftOf(connection.name, current));
  const save = useMutation({
    mutationFn: (next: ConnectionDraft) =>
      scope.run((signal) =>
        responseData(
          browserChangeSignInConnection({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { connectionId: connection.connectionId },
            body: {
              expectedRevision: connection.revision,
              name: connection.name,
              configuration: { ...current, conditions: configurationOf(next).conditions },
              clientSecret: null,
            },
          }),
        ),
      ),
    onSuccess: () => {
      refreshSignIn(scope);
      onClose('saved');
    },
  });
  return (
    <SettingDialog
      title="Who can join"
      wide
      action="Save"
      write={write}
      pending={save.isPending}
      error={save.error}
      errorTitle="Who can join was not changed"
      description={connection.state === 'Enabled' ? 'Saved changes wait for a test sign-in and activation.' : undefined}
      onSubmit={() => save.mutate(draft)}
      onClose={onClose}
    >
      <WhoCanJoin draft={draft} set={(next) => setDraft((value) => ({ ...value, ...next }))} />
    </SettingDialog>
  );
}

/** Disable at the bottom of the page, with the members who would be left without a way to sign in and how sign-in is recovered. */
function DisableSection({ entry, onDisable }: { entry: BrowserSignInConnection; onDisable: () => void }) {
  const only = Number(entry.membersOnlyThroughConnection);
  return (
    <section className="mt-8 grid gap-3 border-t pt-8">
      <h2 className="text-base font-semibold">Disable connection</h2>
      <div className="flex flex-wrap items-center gap-x-4 gap-y-2">
        <Button variant="destructive" onClick={onDisable} aria-describedby="sign-in-disable-effect">
          Disable connection
        </Button>
        <p id="sign-in-disable-effect">
          {only > 0 ? (
            <>
              <span className="font-medium text-warning">
                {only} member{only === 1 ? ' signs' : 's sign'} in only through it
              </span>{' '}
              and couldn’t sign in while it is disabled.
            </>
          ) : (
            <span className="text-muted-foreground">Every member can also sign in another way.</span>
          )}
        </p>
      </div>
      <details>
        <summary className="w-fit cursor-pointer font-medium">If no administrator can sign in</summary>
        <div className="mt-2">
          <RecoveryText />
        </div>
      </details>
    </section>
  );
}

const isDraft = (entry: BrowserSignInConnection) => entry.connection.state === 'Draft' || entry.connection.state === 'Tested';

function RemoveSection({ entry, onRemove, className }: { entry: BrowserSignInConnection; onRemove: () => void; className?: string }) {
  const effect = isDraft(entry)
    ? 'Deletes this draft and its client secret.'
    : `Deletes its configuration and client secret.${entry.connection.state === 'Enabled' ? ' Sessions and signed-in clients through it end.' : ''}`;
  return (
    <section className={cn('grid gap-3 border-t pt-8', className)}>
      <h2 className="text-base font-semibold">Remove connection</h2>
      <div className="flex flex-wrap items-center gap-x-4 gap-y-2">
        <Button variant="destructive" onClick={onRemove} aria-describedby="sign-in-remove-effect">
          Remove connection
        </Button>
        <p id="sign-in-remove-effect" className="text-muted-foreground">
          {effect}
        </p>
      </div>
    </section>
  );
}

/** Confirms removal: a draft loses only its configuration and secret; a connection people used names who and what it leaves without sign-in. */
function RemoveConnection({ entry, onClose }: { entry: BrowserSignInConnection; onClose: () => void }) {
  const write = useWriteAction('SignInWrite');
  const scope = useSecurityScope();
  const navigate = useNavigate();
  const { connection } = entry;
  const remove = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserRemoveSignInConnection({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { connectionId: connection.connectionId },
            body: { expectedRevision: connection.revision },
          }),
        ),
      ),
    // The list opens without the removed connection, and its page does not read it again.
    onSuccess: () => {
      scope.queries.setQueryData(
        signInConnectionsQuery(scope).queryKey,
        (data) => data && { ...data, connections: data.connections.filter((item) => item.connectionId !== connection.connectionId) },
      );
      void navigate({ to: '/settings/sign-in', replace: true }).then(() => {
        scope.queries.removeQueries({ queryKey: signInKeys.connection(scope, connection.connectionId) });
        refreshSignIn(scope);
      });
    },
  });
  const members = Number(entry.membersOnlyThroughConnection),
    clients = Number(entry.clientConnectionCount);
  return (
    <ConfirmDialog
      write={write}
      title={`Remove ${connection.name}?`}
      description={
        isDraft(entry) ? (
          <p>The draft and its client secret are deleted. This cannot be undone.</p>
        ) : (
          <>
            <ul className="grid list-disc gap-1 pl-5">
              <li>
                {members === 0
                  ? 'Every member can also sign in another way.'
                  : connection.state === 'Enabled'
                    ? `${members} member${members === 1 ? ' signs' : 's sign'} in only through this connection and will be unable to sign in.`
                    : `${members} member${members === 1 ? ' has' : 's have'} no other way to sign in.`}
              </li>
              {connection.state === 'Enabled' && (
                <li>
                  Sessions through this connection end
                  {clients > 0 ? `, and ${clients} signed-in client${clients === 1 ? '' : 's'} must sign in again` : ''}.
                </li>
              )}
              {connection.preferred && <li>The sign-in page will no longer offer it first.</li>}
            </ul>
            <p>Its configuration and client secret are deleted. This cannot be undone.</p>
          </>
        )
      }
      action="Remove connection"
      pendingAction="Removing…"
      destructive
      pending={remove.isPending}
      error={remove.error ?? undefined}
      errorTitle="The connection was not removed"
      onConfirm={() => remove.mutate()}
      onClose={onClose}
    />
  );
}

const groupsErrors: Record<BrowserGroupsError, string> = {
  Missing: 'The sign-in had no groups claim, and this connection fails such sign-ins.',
  Malformed: 'The groups claim is not a list of group values, so the sign-in would fail.',
  Overage: 'The provider left the groups out because the account is in too many, so the sign-in would fail.',
};

function TestResult({ test, entry }: { test: BrowserSignInTest; entry: BrowserSignInConnection }) {
  const current = entry.candidate?.revision === test.revision;
  const groups = test.groups,
    unmapped = test.unmappedGroupValues;
  const lines: { ok: boolean; text: string }[] = [
    {
      ok: test.admitted,
      text: test.admitted ? 'The admission conditions admit this identity.' : 'The admission conditions do not admit this identity.',
    },
    {
      ok: test.resolvedToTester,
      text: test.resolvedToTester
        ? 'It signs in to your existing account.'
        : test.actorId
          ? 'It signs in to another existing account, not yours.'
          : 'It would create a new account.',
    },
    {
      ok: test.keepsAdministrator,
      text: test.keepsAdministrator
        ? 'You keep administrator access after activation.'
        : 'You would not keep administrator access through this connection.',
    },
    ...(test.groupsError ? [{ ok: false, text: groupsErrors[test.groupsError] }] : []),
  ];
  if (!current)
    return (
      <p className="text-muted-foreground">
        The connection changed after the last test sign-in on {formatDateTime(test.testedAt)}. Test it again before activating.
      </p>
    );
  return (
    <div className="grid gap-3">
      <dl className="divide-y border-y">
        <Row label="Tested">{formatDateTime(test.testedAt)}</Row>
        <Row label="Name">{test.displayName ?? '—'}</Row>
        <Row label="Email">{test.email ?? '—'}</Row>
        <Row label="Subject">
          <span className="break-all font-mono text-code">{test.subject}</span>
        </Row>
        {groups && (
          <Row label="Groups">
            {groups.length === 0 ? (
              'No groups from this sign-in'
            ) : (
              <span className="inline-flex flex-wrap gap-x-1">
                {groups.map((group, index) => (
                  <span key={group.groupId}>
                    <Link to="/settings/groups/$groupId" params={{ groupId: group.groupId }} className="link">
                      {group.name}
                    </Link>
                    {index < groups.length - 1 && ','}
                  </span>
                ))}
              </span>
            )}
          </Row>
        )}
        {unmapped.length > 0 && (
          <Row label="Other group values">
            <span className="grid gap-1">
              <span className="break-all font-mono text-code">{unmapped.join(', ')}</span>
              <span className="text-muted-foreground">No group lists {unmapped.length === 1 ? 'this value' : 'these values'}.</span>
            </span>
          </Row>
        )}
      </dl>
      <ul className="grid gap-1.5">
        {lines.map((line) => (
          <li key={line.text} className="flex items-start gap-2">
            {line.ok ? (
              <CheckCircle2Icon className="mt-0.5 size-4 shrink-0 text-success" aria-hidden="true" />
            ) : (
              <XCircleIcon className="mt-0.5 size-4 shrink-0 text-danger" aria-hidden="true" />
            )}
            {line.text}
          </li>
        ))}
      </ul>
    </div>
  );
}

function Row({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="grid gap-x-4 gap-y-1 py-2.5 sm:grid-cols-[10rem_minmax(0,1fr)]">
      <dt className="text-muted-foreground">{label}</dt>
      <dd className="min-w-0">{children}</dd>
    </div>
  );
}

const identityKeys = { Subject: 'Subject (sub)', EntraObjectId: 'Entra object ID (tid and oid)' };
const rows: { label: string; value: (configuration: BrowserSignInConfiguration) => string; mono?: boolean }[] = [
  { label: 'Issuer', value: (x) => x.issuer, mono: true },
  { label: 'Client ID', value: (x) => x.clientId, mono: true },
  { label: 'Identity key', value: (x) => identityKeys[x.subjectMapping] },
  { label: 'Email claim', value: (x) => x.emailClaim ?? '—', mono: true },
  { label: 'Display name claim', value: (x) => x.displayNameClaim ?? '—', mono: true },
  { label: 'Groups claim', value: (x) => x.groupsClaim ?? '—', mono: true },
  {
    label: 'Without the groups claim',
    value: (x) => (!x.groupsClaim ? '—' : x.groupsClaimAbsent === 'Error' ? 'The sign-in fails' : 'No groups'),
  },
  { label: 'Scopes', value: (x) => x.scopes.join(' '), mono: true },
];

/** The configuration in use and, when there are unactivated changes, the pending values beside it with changed rows marked. */
function ConfigurationRows({
  working,
  candidate,
}: {
  working?: BrowserSignInConfiguration | null;
  candidate?: BrowserSignInConfiguration | null;
}) {
  const value = (text: string, mono?: boolean) => <span className={mono ? 'break-all font-mono text-code' : undefined}>{text}</span>;
  if (!working || !candidate) {
    const configuration = (working ?? candidate)!;
    return (
      <dl className="divide-y border-y">
        {rows.map((row) => (
          <Row key={row.label} label={row.label}>
            {value(row.value(configuration), row.mono)}
          </Row>
        ))}
      </dl>
    );
  }
  return (
    <dl className="divide-y border-y">
      {rows.map((row) => {
        const before = row.value(working),
          after = row.value(candidate);
        return (
          <Row key={row.label} label={row.label}>
            {before === after ? (
              value(before, row.mono)
            ) : (
              <span className="grid gap-1">
                <span>
                  <span className="text-muted-foreground">In use: </span>
                  {value(before, row.mono)}
                </span>
                <span>
                  <Badge variant="warning" className="mr-2">
                    Pending
                  </Badge>
                  {value(after, row.mono)}
                </span>
              </span>
            )}
          </Row>
        );
      })}
    </dl>
  );
}

function EditPanel({
  entry,
  configuration,
  onClose,
}: {
  entry: BrowserSignInConnection;
  configuration: BrowserSignInConfiguration;
  onClose: () => void;
}) {
  const write = useWriteAction('SignInWrite');
  const scope = useSecurityScope();
  const save = useMutation({
    mutationFn: (draft: ConnectionDraft) =>
      scope.run((signal) =>
        responseData(
          browserChangeSignInConnection({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { connectionId: entry.connection.connectionId },
            body: {
              expectedRevision: entry.connection.revision,
              name: draft.name.trim(),
              configuration: configurationOf(draft),
              clientSecret: draft.clientSecret || null,
            },
          }),
        ),
      ),
    onSuccess: () => {
      refreshSignIn(scope);
      onClose();
    },
  });
  return (
    <Section
      title="Edit connection"
      className="mt-8 max-w-2xl"
      description={
        entry.connection.state === 'Enabled'
          ? 'Saved changes wait for a test sign-in and activation. Until then, sign-in keeps the configuration in use.'
          : undefined
      }
    >
      {save.isError && <Failure error={save.error} title="The changes were not saved" />}
      <ConnectionForm
        initial={draftOf(entry.connection.name, configuration)}
        existing
        busy={save.isPending}
        write={write}
        submit={(draft) => save.mutate(draft)}
        cancel={onClose}
      />
    </Section>
  );
}

function ReplaceSecret({ entry, onClose }: { entry: BrowserSignInConnection; onClose: () => void }) {
  const write = useWriteAction('SignInWrite');
  const scope = useSecurityScope();
  const id = useId();
  const [secret, setSecret] = useState('');
  const replace = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserRotateSignInSecret({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { connectionId: entry.connection.connectionId },
            body: { expectedRevision: entry.connection.revision, clientSecret: secret },
          }),
        ),
      ),
    onSuccess: () => {
      refreshSignIn(scope);
      onClose();
    },
  });
  return (
    <SettingDialog
      title="Replace client secret"
      action="Replace secret"
      pendingAction="Replacing…"
      write={write}
      ready={secret !== ''}
      pending={replace.isPending}
      error={replace.error}
      errorTitle="The secret was not replaced"
      onSubmit={() => replace.mutate()}
      onClose={onClose}
      description="The new secret replaces the current one at once, for sign-in and for pending changes. Sessions stay signed in."
    >
      <Field id={`${id}-secret`} label="New client secret">
        <Input
          id={`${id}-secret`}
          type="password"
          value={secret}
          onChange={(event) => setSecret(event.target.value)}
          autoComplete="new-password"
        />
      </Field>
    </SettingDialog>
  );
}

function DisableConnection({ entry, onClose }: { entry: BrowserSignInConnection; onClose: () => void }) {
  const write = useWriteAction('SignInWrite');
  const scope = useSecurityScope();
  const disable = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserDisableSignInConnection({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { connectionId: entry.connection.connectionId },
            body: { expectedRevision: entry.connection.revision },
          }),
        ),
      ),
    onSuccess: () => {
      refreshSignIn(scope);
      onClose();
    },
  });
  const only = Number(entry.membersOnlyThroughConnection);
  return (
    <ConfirmDialog
      write={write}
      title={`Disable ${entry.connection.name}?`}
      description={
        <p>
          Nobody can sign in through it until it is enabled again
          {only > 0 ? `, so ${only} member${only === 1 ? '' : 's'} with no other way to sign in will be unable to sign in` : ''}.
          {entry.connection.preferred && ' The sign-in page will no longer offer it first.'}
        </p>
      }
      action="Disable"
      pendingAction="Disabling…"
      destructive
      pending={disable.isPending}
      error={disable.error ?? undefined}
      errorTitle="The connection was not disabled"
      onConfirm={() => disable.mutate()}
      onClose={onClose}
    />
  );
}

/** Confirms activating changes to the issuer, client ID or identity key, with what the tested sign-in showed and what activation ends. */
function ActivateMigration({
  entry,
  test,
  activate,
  onClose,
}: {
  entry: BrowserSignInConnection;
  test: BrowserSignInTest;
  activate: () => Promise<unknown>;
  onClose: () => void;
}) {
  const write = useWriteAction('SignInWrite');
  const [failure, setFailure] = useState<unknown>();
  const [busy, setBusy] = useState(false);
  const members = Number(entry.membersOnlyThroughConnection),
    clients = Number(entry.clientConnectionCount);
  const confirm = async () => {
    setBusy(true);
    setFailure(undefined);
    try {
      await activate();
      onClose();
    } catch (error) {
      setFailure(error);
    } finally {
      setBusy(false);
    }
  };
  return (
    <ConfirmDialog
      write={write}
      title={`Activate changes to ${entry.connection.name}?`}
      description={
        <>
          <p>The changes alter the issuer, client ID or identity key, so sign-ins may identify different accounts.</p>
          <ul className="grid list-disc gap-1 pl-5">
            <li>
              {test.resolvedToTester
                ? 'Your test sign-in reached your existing account.'
                : 'Your test sign-in did not reach your existing account.'}
            </li>
            <li>
              {members === 0
                ? 'No member signs in only through this connection.'
                : `${members} member${members === 1 ? ' signs' : 's sign'} in only through this connection. They appear as new accounts unless they link another allowed connection first.`}
            </li>
            <li>
              Sessions through this connection end
              {clients > 0 ? `, and ${clients} signed-in client${clients === 1 ? '' : 's'} must sign in again` : ''}.
            </li>
          </ul>
        </>
      }
      action="Activate changes"
      pendingAction="Activating…"
      pending={busy}
      error={failure}
      errorTitle="The changes were not activated"
      onConfirm={() => void confirm()}
      onClose={onClose}
    />
  );
}
