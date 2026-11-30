import { useCallback, useEffect, useRef, useState, type ReactNode } from 'react';
import { CheckIcon } from 'lucide-react';
import {
  browserActivateSetupConnection,
  browserAppointAdministrator,
  browserChangeSetupConnection,
  browserCompleteSetup,
  browserConsumeSetupHandOff,
  browserCreateSetupConnection,
  browserCreateSetupHandOff,
  browserCreateSetupWorkspace,
  browserDetachSetupDirectory,
  browserDisableSetupConnection,
  browserEndRecovery,
  browserRotateSetupSecret,
  browserSetSetupAllowedConnections,
  browserSetupStatus,
  browserStartRecovery,
  browserStartSetup,
  browserSyncSetupDirectory,
  type BrowserBundledProvider,
  type BrowserSetupConnection,
  type BrowserSetupDirectory,
  type BrowserSetupSession,
  type BrowserSetupStatus,
  type BrowserSetupTest,
} from '../../api/generated';
import { alreadyExists, BrowserError, browserClient, responseData } from '../../api/http';
import { returnedSignIn, type SignInFailureReason } from '../../app/tenants';
import { isTenantSlug } from '../../routes/search';
import { Brand, Failure, Loading } from '../../components/Primitives';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Checkbox } from '@/components/ui/checkbox';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { NativeSelect, NativeSelectOption } from '@/components/ui/native-select';
import { cn } from '@/lib/utils';
import { Callback, ConnectionForm, TestSignInFailure } from './ConnectionForm';
import { bundledDraft, configurationOf, draftOf, newDraft, type ConnectionDraft } from './templates';

type Outcome = { title: string; message: string; signInUrl: string; workspace: string };
type Fragment = { kind: 'handoff' | 'recovery'; value: string };

// The hand-off code or recovery capability arrives in the fragment, which never reaches a server log; it is read once and removed
// from the address before anything else runs.
let fragment: Fragment | null | undefined;
function takeFragment(): Fragment | null {
  if (fragment !== undefined) return fragment;
  const values = new URLSearchParams(window.location.hash.slice(1));
  const handoff = values.get('handoff'),
    recovery = values.get('recovery');
  fragment = handoff ? { kind: 'handoff', value: handoff } : recovery ? { kind: 'recovery', value: recovery } : null;
  if (window.location.hash) window.history.replaceState(null, '', window.location.pathname);
  return fragment;
}

type Attempt = { kind: 'test' | 'verification'; connectionId: string };
type ReturnedFailure = { reason: SignInFailureReason; attempt?: Attempt };

// Every setup sign-in returns to /setup, so the page remembers which one it started to show a failure beside it.
const attemptKey = 'corfedo.setup.sign-in';
function startSignIn(attempt: Attempt) {
  try {
    window.sessionStorage.setItem(attemptKey, JSON.stringify(attempt));
  } catch {
    /* Without storage a recovery failure shows above both sections. */
  }
  window.location.assign(`/web-api/setup/connections/${attempt.connectionId}/${attempt.kind === 'test' ? 'test' : 'verify'}`);
}
function takeAttempt(): Attempt | undefined {
  try {
    const value = window.sessionStorage.getItem(attemptKey);
    window.sessionStorage.removeItem(attemptKey);
    return value ? (JSON.parse(value) as Attempt) : undefined;
  } catch {
    return undefined;
  }
}
let failureRead: { failure?: ReturnedFailure } | undefined;
function returnedFailure(): ReturnedFailure | undefined {
  if (!failureRead) {
    const attempt = takeAttempt(),
      reason = returnedSignIn().reason;
    failureRead = { failure: reason && { reason, attempt } };
  }
  return failureRead.failure;
}

/**
 * Installation setup and recovery, without a browser session. Setup leads through the secret, the workspace, its sign-in connection and a
 * test sign-in that confirms the first administrator; recovery repairs sign-in connections and, separately, appoints an administrator.
 */
export function SetupPage() {
  const [status, setStatus] = useState<BrowserSetupStatus>();
  const [failure, setFailure] = useState<unknown>();
  const [notice, setNotice] = useState<string>();
  const [busy, setBusy] = useState(false);
  const [outcome, setOutcome] = useState<Outcome>();
  const returned = returnedFailure();
  const started = useRef(false);
  const hadSession = useRef(false);
  const load = useCallback(async () => {
    const next = await responseData(browserSetupStatus({ client: browserClient }));
    if (hadSession.current && !next.session && !next.completed)
      setNotice('Your setup session has ended. Enter the setup secret again to continue.');
    hadSession.current = next.session != null;
    setStatus(next);
    return next;
  }, []);
  useEffect(() => {
    document.title = 'Set up · Corfedo';
    if (started.current) return;
    started.current = true;
    void (async () => {
      try {
        const initial = await load();
        const pending = takeFragment();
        if (!pending) return;
        const headers = { 'X-Corfedo-CSRF': initial.antiforgeryToken };
        try {
          await responseData(
            pending.kind === 'handoff'
              ? browserConsumeSetupHandOff({ client: browserClient, headers, body: { code: pending.value } })
              : browserStartRecovery({ client: browserClient, headers, body: { capability: pending.value } }),
          );
        } catch (error) {
          setNotice(
            error instanceof BrowserError && error.status === 429
              ? 'Too many attempts. Try again in a minute.'
              : error instanceof Error
                ? error.message
                : undefined,
          );
        }
        await load();
      } catch (error) {
        setFailure(error);
      }
    })();
  }, [load]);

  /** Runs a change with the antiforgery token, then reloads the status; an ended session returns to the first step. */
  const change = async (action: (headers: Record<string, string>) => Promise<unknown>) => {
    if (!status) return;
    setBusy(true);
    setFailure(undefined);
    setNotice(undefined);
    try {
      await action({ 'X-Corfedo-CSRF': status.antiforgeryToken });
      await load();
    } catch (error) {
      setFailure(error);
      if (error instanceof BrowserError && (error.status === 401 || error.status === 409)) await load().catch(() => undefined);
    } finally {
      setBusy(false);
    }
  };

  const session = status?.session;
  const title = session?.purpose === 'Recovery' ? `Recover ${session.workspace?.name ?? 'workspace'}` : 'Set up Corfedo';
  return (
    <main className="grid min-h-dvh justify-items-center bg-background px-4 py-10">
      <div className="w-full max-w-[44rem]">
        <Brand className="mb-8 h-8 w-auto" />
        <h1 className="text-xl font-semibold text-balance">{outcome?.title ?? title}</h1>
        {notice && (
          <p role="status" className="mt-4 rounded-lg bg-warning-container px-4 py-3 text-warning">
            {notice}
          </p>
        )}
        {failure !== undefined && <Failure error={failure} title={failureTitle(failure)} changed={setupChanged} />}
        <div className="mt-6">
          {outcome ? (
            <Finished outcome={outcome} />
          ) : !status ? (
            failure === undefined && <Loading>Checking setup…</Loading>
          ) : session?.purpose === 'Recovery' ? (
            <Recovery session={session} busy={busy} change={change} finish={setOutcome} returned={returned} />
          ) : session ? (
            <Setup status={status} session={session} busy={busy} change={change} finish={setOutcome} returned={returned} />
          ) : (
            <Start status={status} busy={busy} change={change} />
          )}
        </div>
      </div>
    </main>
  );
}

type Change = (action: (headers: Record<string, string>) => Promise<unknown>) => Promise<void>;

const setupChanged = 'Setup changed in the meantime. Review the refreshed step.';

function failureTitle(error: unknown) {
  if (!(error instanceof BrowserError)) return undefined;
  if (error.status === 409 && !alreadyExists(error)) return setupChanged;
  if (error.status === 429) return 'Too many attempts. Try again in a minute.';
  return undefined;
}

/** No setup session: the secret on the base address, or what to do elsewhere. */
function Start({ status, busy, change }: { status: BrowserSetupStatus; busy: boolean; change: Change }) {
  const [secret, setSecret] = useState('');
  if (status.completed)
    return (
      <div className="grid gap-4">
        <p>This installation is set up. A recovery link from the deployment command opens recovery here.</p>
        <Button asChild size="lg" className="w-fit">
          <a href="/">Go to sign-in</a>
        </Button>
      </div>
    );
  if (!status.base) return <p>Setup starts on the installation’s base address with the setup secret.</p>;
  return (
    <Steps>
      <Step number={1} title="Setup secret" state="current">
        <form
          className="grid gap-4"
          onSubmit={(event) => {
            event.preventDefault();
            void change((headers) => responseData(browserStartSetup({ client: browserClient, headers, body: { secret } }))).then(() =>
              setSecret(''),
            );
          }}
        >
          <div className="grid gap-2">
            <Label htmlFor="setup-secret">Setup secret</Label>
            <Input
              id="setup-secret"
              type="password"
              value={secret}
              onChange={(event) => setSecret(event.target.value)}
              required
              autoComplete="off"
            />
            <p className="text-muted-foreground">The operator configured it in the installation’s setup secret file.</p>
          </div>
          <Button size="lg" className="w-fit" disabled={busy || !secret}>
            {busy ? 'Checking…' : 'Continue'}
          </Button>
        </form>
      </Step>
      <Step number={2} title="Workspace" state="upcoming" />
      <Step number={3} title="Sign-in connection" state="upcoming" />
      <Step number={4} title="Test and confirm" state="upcoming" />
    </Steps>
  );
}

function Setup({
  status,
  session,
  busy,
  change,
  finish,
  returned,
}: {
  status: BrowserSetupStatus;
  session: BrowserSetupSession;
  busy: boolean;
  change: Change;
  finish: (outcome: Outcome) => void;
  returned?: ReturnedFailure;
}) {
  const workspace = session.workspace;
  const entry = session.connections.find((x) => !x.connection.managed);
  const candidate = entry?.candidate;
  const connectionState = !workspace || !session.onWorkspaceHost ? 'upcoming' : candidate ? 'done' : 'current';
  return (
    <Steps>
      <Step number={1} title="Setup secret" state="done">
        <p className="text-muted-foreground">Accepted. This setup session ends at {time(session.expiresAt)}.</p>
      </Step>
      <Step number={2} title="Workspace" state={workspace && session.onWorkspaceHost ? 'done' : 'current'}>
        {workspace ? (
          <WorkspaceCreated workspace={workspace} onHost={session.onWorkspaceHost} busy={busy} change={change} />
        ) : (
          <WorkspaceForm suffix={status.addressSuffix} busy={busy} change={change} />
        )}
      </Step>
      <Step number={3} title="Sign-in connection" state={connectionState}>
        {workspace && session.onWorkspaceHost && (
          <ConnectionStep entry={entry} bundled={session.bundledProvider} busy={busy} change={change} />
        )}
      </Step>
      <Step number={4} title="Test and confirm" state={candidate ? 'current' : 'upcoming'}>
        {entry && candidate && workspace && (
          <>
            <p className="text-muted-foreground">
              Sign in with the account that will administer {workspace.name}. The provider returns you here.
            </p>
            {returned && <TestSignInFailure reason={returned.reason} attempt="test" />}
            <TestResult
              test={
                session.test?.verification === false && session.test.connectionId === entry.connection.connectionId
                  ? session.test
                  : undefined
              }
              revision={candidate.revision}
              workspace={workspace.name}
              confirm={() =>
                void change(async (headers) => {
                  const done = await responseData(
                    browserCompleteSetup({ client: browserClient, headers, body: { connectionId: entry.connection.connectionId } }),
                  );
                  finish({
                    title: 'Setup is complete',
                    workspace: workspace.name,
                    signInUrl: done.signInUrl,
                    message: `You administer ${workspace.name}. Sign in to start using it.`,
                  });
                })
              }
              busy={busy}
              confirmLabel="Confirm administrator"
            />
            <Button
              className="w-fit"
              variant={session.test ? 'outline' : 'default'}
              disabled={busy}
              onClick={() => startSignIn({ kind: 'test', connectionId: entry.connection.connectionId })}
            >
              {session.test || returned ? 'Test sign-in again' : 'Test sign-in'}
            </Button>
          </>
        )}
      </Step>
    </Steps>
  );
}

function WorkspaceForm({ suffix, busy, change }: { suffix?: string | null; busy: boolean; change: Change }) {
  const [name, setName] = useState('');
  const [slug, setSlug] = useState('');
  const [edited, setEdited] = useState(false);
  const value = edited ? slug : slugOf(name);
  const valid = isTenantSlug(value);
  return (
    <form
      className="grid gap-4"
      onSubmit={(event) => {
        event.preventDefault();
        if (valid)
          void change((headers) =>
            responseData(browserCreateSetupWorkspace({ client: browserClient, headers, body: { name: name.trim(), slug: value } })),
          );
      }}
    >
      <div className="grid gap-2">
        <Label htmlFor="workspace-name">Workspace name</Label>
        <Input
          id="workspace-name"
          value={name}
          onChange={(event) => setName(event.target.value)}
          required
          maxLength={200}
          autoComplete="organization"
        />
      </div>
      <div className="grid gap-2">
        <Label htmlFor="workspace-slug">Address</Label>
        <Input
          id="workspace-slug"
          value={value}
          onChange={(event) => {
            setEdited(true);
            setSlug(event.target.value.toLowerCase());
          }}
          required
          maxLength={40}
          autoComplete="off"
          autoCapitalize="none"
          spellCheck={false}
          aria-invalid={value.length > 0 && !valid}
          aria-describedby="workspace-slug-hint"
        />
        <p id="workspace-slug-hint" className="text-muted-foreground">
          {value.length > 0 && !valid ? (
            'Use 2–40 lowercase letters, digits and single hyphens, starting and ending with a letter or digit.'
          ) : suffix ? (
            <>
              The workspace’s address is{' '}
              <span className="font-mono text-foreground">
                https://{value || '…'}
                {suffix}
              </span>
              .
            </>
          ) : (
            <>
              This installation serves the workspace on <span className="font-mono text-foreground">{window.location.origin}</span>.
            </>
          )}
        </p>
      </div>
      <Button size="lg" className="w-fit" disabled={busy || !name.trim() || !valid}>
        {busy ? 'Creating…' : 'Create workspace'}
      </Button>
    </form>
  );
}

function WorkspaceCreated({
  workspace,
  onHost,
  busy,
  change,
}: {
  workspace: NonNullable<BrowserSetupSession['workspace']>;
  onHost: boolean;
  busy: boolean;
  change: Change;
}) {
  return (
    <div className="grid gap-3">
      <p>
        <strong className="font-medium">{workspace.name}</strong> at <span className="font-mono">{workspace.origin}</span>
      </p>
      {!onHost && (
        <>
          <p className="text-muted-foreground">
            Setup continues on the workspace’s address, where its sign-in runs. Your setup session moves with you, and the secret is not
            needed again.
          </p>
          <Button
            size="lg"
            className="w-fit"
            disabled={busy}
            onClick={() =>
              void change(async (headers) => {
                const handOff = await responseData(browserCreateSetupHandOff({ client: browserClient, headers }));
                window.location.assign(handOff.url);
              })
            }
          >
            Continue on {new URL(workspace.origin).host}
          </Button>
        </>
      )}
    </div>
  );
}

function ConnectionStep({
  entry,
  bundled,
  busy,
  change,
}: {
  entry?: BrowserSetupConnection;
  bundled?: BrowserBundledProvider | null;
  busy: boolean;
  change: Change;
}) {
  const [editing, setEditing] = useState(false);
  if (!entry)
    return (
      <ConnectionForm
        initial={bundled ? bundledDraft(bundled) : newDraft('EntraId')}
        existing={false}
        busy={busy}
        bundled={bundled}
        submit={(draft) =>
          void change((headers) =>
            responseData(
              browserCreateSetupConnection({
                client: browserClient,
                headers,
                body: { name: draft.name.trim(), configuration: configurationOf(draft), clientSecret: draft.clientSecret },
              }),
            ),
          )
        }
      />
    );
  const revision = entry.candidate ?? entry.working;
  return (
    <div className="grid gap-4">
      <Callback url={entry.callbackUrl} template={revision?.configuration.template === 'Bundled' ? 'Bundled' : undefined} />
      {editing && revision ? (
        <ConnectionForm
          initial={draftOf(entry.connection.name, revision.configuration)}
          existing
          busy={busy}
          cancel={() => setEditing(false)}
          bundled={bundled}
          submit={(draft) => void save(change, entry, draft).then(() => setEditing(false))}
        />
      ) : (
        <div className="flex flex-wrap items-center gap-3">
          <span>
            <strong className="font-medium">{entry.connection.name}</strong>{' '}
            <span className="text-muted-foreground">{entry.connection.issuer}</span>
          </span>
          <Button variant="outline" size="sm" onClick={() => setEditing(true)} disabled={busy}>
            Edit
          </Button>
        </div>
      )}
    </div>
  );
}

function save(change: Change, entry: BrowserSetupConnection, draft: ConnectionDraft) {
  return change((headers) =>
    responseData(
      browserChangeSetupConnection({
        client: browserClient,
        headers,
        path: { connectionId: entry.connection.connectionId },
        body: {
          expectedRevision: entry.connection.revision,
          name: draft.name.trim(),
          configuration: configurationOf(draft),
          clientSecret: draft.clientSecret || null,
        },
      }),
    ),
  );
}

/** The session's test or verification sign-in of a revision and, when it may become an administrator, the confirmation. */
function TestResult({
  test,
  revision,
  workspace,
  confirm,
  busy,
  confirmLabel,
}: {
  test?: BrowserSetupTest;
  revision: string;
  workspace: string;
  confirm: () => void;
  busy: boolean;
  confirmLabel: string;
}) {
  if (!test) return null;
  if (test.revision !== revision) return <p className="text-warning">The connection changed after the last test sign-in. Test it again.</p>;
  const name = test.displayName || test.email || test.subject;
  return (
    <div className="grid gap-3 rounded-lg border p-4">
      <dl className="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1">
        <dt className="text-muted-foreground">Name</dt>
        <dd>{test.displayName ?? '—'}</dd>
        <dt className="text-muted-foreground">Email</dt>
        <dd>{test.email ?? '—'}</dd>
        <dt className="text-muted-foreground">Subject</dt>
        <dd className="break-all font-mono text-sm">{test.subject}</dd>
      </dl>
      {test.actorDisabled ? (
        <p className="text-danger">This account is disabled and cannot become an administrator. Test with another account.</p>
      ) : !test.admitted ? (
        <p className="text-danger">
          This identity does not satisfy the connection’s admission conditions. Change the conditions, or test with an account that
          satisfies them.
        </p>
      ) : (
        <>
          <p>
            {test.verification ? (
              <>
                {name} becomes an administrator of {workspace}.
              </>
            ) : (
              <>This identity becomes the administrator of {workspace}.</>
            )}
          </p>
          <Button className="w-fit" onClick={confirm} disabled={busy}>
            {confirmLabel}
          </Button>
        </>
      )}
    </div>
  );
}

function Recovery({
  session,
  busy,
  change,
  finish,
  returned,
}: {
  session: BrowserSetupSession;
  busy: boolean;
  change: Change;
  finish: (outcome: Outcome) => void;
  returned?: ReturnedFailure;
}) {
  const workspace = session.workspace!;
  const [adding, setAdding] = useState(false);
  const usable = session.connections.filter((x) => x.connection.state === 'Enabled' && x.connection.allowed && x.working);
  const [verifyWith, setVerifyWith] = useState(usable[0]?.connection.connectionId ?? '');
  const verification = session.test?.verification ? session.test : undefined;
  const verified = verification && session.connections.find((x) => x.connection.connectionId === verification.connectionId);
  const signIn = workspace.origin;
  const failedVerification = returned?.attempt?.kind === 'verification' ? returned : undefined;
  return (
    <div className="grid gap-8">
      {returned && !returned.attempt && <TestSignInFailure reason={returned.reason} attempt="test" />}
      <p className="text-muted-foreground">
        Recovery of {workspace.name} at <span className="font-mono">{workspace.origin}</span>. This recovery session ends at{' '}
        {time(session.expiresAt)}.
      </p>
      <section className="grid gap-4">
        <div className="grid gap-1">
          <h2 className="text-base font-semibold">Repair sign-in</h2>
          <p className="text-muted-foreground">
            Repair does not change who administers the workspace. Deployment-managed connections are read-only here.
          </p>
        </div>
        {session.connections.length === 0 && <p>This workspace has no sign-in connection.</p>}
        {session.connections.map((entry) => (
          <RecoveryConnection
            key={entry.connection.connectionId}
            entry={entry}
            session={session}
            busy={busy}
            change={change}
            failure={
              returned?.attempt?.kind === 'test' && returned.attempt.connectionId === entry.connection.connectionId
                ? returned.reason
                : undefined
            }
          />
        ))}
        {adding ? (
          <ConnectionForm
            initial={newDraft('Generic')}
            existing={false}
            busy={busy}
            cancel={() => setAdding(false)}
            submit={(draft) =>
              void change((headers) =>
                responseData(
                  browserCreateSetupConnection({
                    client: browserClient,
                    headers,
                    body: { name: draft.name.trim(), configuration: configurationOf(draft), clientSecret: draft.clientSecret },
                  }),
                ),
              ).then(() => setAdding(false))
            }
          />
        ) : (
          <Button variant="outline" className="w-fit" onClick={() => setAdding(true)} disabled={busy}>
            Add connection
          </Button>
        )}
        {session.connections.length > 0 && <AllowedConnections session={session} busy={busy} change={change} />}
      </section>
      {session.directories.length > 0 && <RecoveryDirectories session={session} busy={busy} change={change} />}
      <section className="grid gap-4">
        <div className="grid gap-1">
          <h2 className="text-base font-semibold">Appoint an administrator</h2>
          <p className="text-muted-foreground">
            Verify a sign-in through an enabled, allowed connection. A removed or suspended member of this workspace is restored as an
            active administrator. A provisioning directory that keeps the person out must stop requiring provisioning or be detached first.
            Appointing ends recovery.
          </p>
        </div>
        {usable.length === 0 ? (
          <p>No connection is enabled and allowed. Repair sign-in first.</p>
        ) : (
          <div className="flex flex-wrap items-end gap-2">
            <div className="grid gap-2">
              <Label htmlFor="verify-connection">Connection</Label>
              <NativeSelect id="verify-connection" value={verifyWith} onChange={(event) => setVerifyWith(event.target.value)}>
                {usable.map((x) => (
                  <NativeSelectOption key={x.connection.connectionId} value={x.connection.connectionId}>
                    {x.connection.name}
                  </NativeSelectOption>
                ))}
              </NativeSelect>
            </div>
            <Button
              variant={verification ? 'outline' : 'default'}
              disabled={busy || !verifyWith}
              onClick={() => startSignIn({ kind: 'verification', connectionId: verifyWith })}
            >
              {verification || failedVerification ? 'Verify sign-in again' : 'Verify sign-in'}
            </Button>
          </div>
        )}
        {failedVerification && <TestSignInFailure reason={failedVerification.reason} attempt="verification" />}
        {verification && verified?.working && (
          <TestResult
            test={verification}
            revision={verified.working.revision}
            workspace={workspace.name}
            busy={busy}
            confirmLabel="Appoint administrator"
            confirm={() =>
              void change(async (headers) => {
                const appointed = await responseData(
                  browserAppointAdministrator({ client: browserClient, headers, body: { connectionId: verification.connectionId } }),
                );
                const name = verification.displayName || verification.email || verification.subject;
                finish({
                  title: 'Administrator appointed',
                  workspace: workspace.name,
                  signInUrl: appointed.signInUrl,
                  message:
                    appointed.appointment === 'Created'
                      ? `${name} is now an administrator of ${workspace.name}.`
                      : `${name}’s membership of ${workspace.name} is restored as an active administrator.`,
                });
              })
            }
          />
        )}
      </section>
      <div className="grid gap-2 border-t pt-6">
        <p className="text-muted-foreground">End recovery to close this session without appointing anyone.</p>
        <Button
          variant="outline"
          className="w-fit"
          disabled={busy}
          onClick={() =>
            void change(async (headers) => {
              await responseData(browserEndRecovery({ client: browserClient, headers }));
              finish({
                title: 'Recovery ended',
                workspace: workspace.name,
                signInUrl: signIn,
                message: 'The recovery link no longer works.',
              });
            })
          }
        >
          End recovery
        </Button>
      </div>
    </div>
  );
}

const directoryStates: Record<BrowserSetupDirectory['state'], string> = {
  Draft: 'Draft',
  Syncing: 'Syncing',
  Required: 'Provisioning required',
  Detached: 'Detached',
};

/** The workspace's provisioning directories: one that requires provisioning can stop requiring it, and any can be detached. */
function RecoveryDirectories({ session, busy, change }: { session: BrowserSetupSession; busy: boolean; change: Change }) {
  const [detaching, setDetaching] = useState<BrowserSetupDirectory>();
  const name = (directory: BrowserSetupDirectory) =>
    session.connections.find((x) => x.connection.connectionId === directory.connectionId)?.connection.name ?? 'Unknown connection';
  return (
    <section className="grid gap-4">
      <div className="grid gap-1">
        <h2 className="text-base font-semibold">Provisioning</h2>
        <p className="text-muted-foreground">
          An identity provider that provisions members can keep everyone out. Stop requiring provisioning to let in members who are not
          provisioned. Detach it when it deactivated or deleted the people who administer the workspace.
        </p>
      </div>
      {session.directories.map((directory) => (
        <article key={directory.directoryId} className="grid gap-3 rounded-lg border p-4" aria-label={name(directory)}>
          <div className="flex flex-wrap items-center gap-2">
            <h3 className="font-medium">{name(directory)}</h3>
            <Badge variant={directory.state === 'Required' ? 'warning' : 'outline'}>{directoryStates[directory.state]}</Badge>
          </div>
          <div className="flex flex-wrap gap-2">
            {directory.state === 'Required' && (
              <Button
                variant="outline"
                size="sm"
                disabled={busy}
                onClick={() =>
                  void change((headers) =>
                    responseData(
                      browserSyncSetupDirectory({
                        client: browserClient,
                        headers,
                        path: { directoryId: directory.directoryId },
                        body: { expectedRevision: directory.revision },
                      }),
                    ),
                  )
                }
              >
                Stop requiring provisioning
              </Button>
            )}
            <Button variant="destructive" size="sm" disabled={busy} onClick={() => setDetaching(directory)}>
              Detach
            </Button>
          </div>
        </article>
      ))}
      {detaching && (
        <ConfirmDialog
          title="Detach provisioning?"
          action="Detach"
          pendingAction="Detaching…"
          destructive
          pending={busy}
          description={
            <p>
              {name(detaching)} stops managing members and groups, and its credentials stop working. Members it deactivated are suspended in
              Corfedo. Members it deleted stay removed. Groups become manual and keep their members.
            </p>
          }
          onConfirm={() =>
            void change((headers) =>
              responseData(
                browserDetachSetupDirectory({
                  client: browserClient,
                  headers,
                  path: { directoryId: detaching.directoryId },
                  body: { expectedRevision: detaching.revision },
                }),
              ),
            ).then(() => setDetaching(undefined))
          }
          onClose={() => setDetaching(undefined)}
        />
      )}
    </section>
  );
}

function RecoveryConnection({
  entry,
  session,
  busy,
  change,
  failure,
}: {
  entry: BrowserSetupConnection;
  session: BrowserSetupSession;
  busy: boolean;
  change: Change;
  failure?: SignInFailureReason;
}) {
  const [mode, setMode] = useState<'view' | 'edit' | 'rotate'>('view');
  const [secret, setSecret] = useState('');
  const { connection } = entry;
  const path = { connectionId: connection.connectionId };
  const transition = { expectedRevision: connection.revision };
  const revision = entry.candidate ?? entry.working;
  const test = session.test?.verification === false && session.test.connectionId === connection.connectionId ? session.test : undefined;
  return (
    <article className="grid gap-3 rounded-lg border p-4" aria-label={connection.name}>
      <div className="flex flex-wrap items-center gap-2">
        <h3 className="font-medium">{connection.name}</h3>
        <Badge variant={connection.state === 'Enabled' ? 'success' : connection.state === 'Disabled' ? 'outline' : 'warning'}>
          {connection.state}
        </Badge>
        {connection.managed && <Badge variant="outline">Managed by deployment</Badge>}
        {connection.allowed && <Badge variant="info">Allowed</Badge>}
        {connection.preferred && <Badge variant="info">Preferred</Badge>}
        {connection.hasCandidate && <Badge variant="warning">Unactivated changes</Badge>}
      </div>
      <p className="break-all text-muted-foreground">{connection.issuer}</p>
      {!connection.managed && (
        <>
          <Callback url={entry.callbackUrl} />
          {mode === 'edit' && revision ? (
            <ConnectionForm
              initial={draftOf(connection.name, revision.configuration)}
              existing
              busy={busy}
              cancel={() => setMode('view')}
              submit={(draft) => void save(change, entry, draft).then(() => setMode('view'))}
            />
          ) : mode === 'rotate' ? (
            <form
              className="grid gap-2"
              onSubmit={(event) => {
                event.preventDefault();
                void change((headers) =>
                  responseData(
                    browserRotateSetupSecret({
                      client: browserClient,
                      headers,
                      path,
                      body: { expectedRevision: connection.revision, clientSecret: secret },
                    }),
                  ),
                ).then(() => {
                  setSecret('');
                  setMode('view');
                });
              }}
            >
              <Label htmlFor={`secret-${connection.connectionId}`}>New client secret</Label>
              <Input
                id={`secret-${connection.connectionId}`}
                type="password"
                value={secret}
                onChange={(event) => setSecret(event.target.value)}
                required
                autoComplete="new-password"
              />
              <div className="flex gap-2">
                <Button disabled={busy || !secret}>Rotate secret</Button>
                <Button type="button" variant="outline" onClick={() => setMode('view')}>
                  Cancel
                </Button>
              </div>
            </form>
          ) : (
            <div className="flex flex-wrap gap-2">
              <Button variant="outline" size="sm" disabled={busy} onClick={() => setMode('edit')}>
                Edit
              </Button>
              <Button variant="outline" size="sm" disabled={busy} onClick={() => setMode('rotate')}>
                Rotate secret
              </Button>
              {entry.candidate && (
                <Button
                  variant="outline"
                  size="sm"
                  disabled={busy}
                  onClick={() => startSignIn({ kind: 'test', connectionId: connection.connectionId })}
                >
                  Test changes
                </Button>
              )}
              {entry.candidate && (
                <Button
                  size="sm"
                  disabled={busy}
                  onClick={() =>
                    void change((headers) =>
                      responseData(browserActivateSetupConnection({ client: browserClient, headers, path, body: transition })),
                    )
                  }
                >
                  Activate changes
                </Button>
              )}
              {connection.state === 'Enabled' && (
                <Button
                  variant="destructive"
                  size="sm"
                  disabled={busy}
                  onClick={() =>
                    void change((headers) =>
                      responseData(browserDisableSetupConnection({ client: browserClient, headers, path, body: transition })),
                    )
                  }
                >
                  Disable
                </Button>
              )}
            </div>
          )}
          {failure && <TestSignInFailure reason={failure} attempt="test" />}
          {test && entry.candidate && <TestOutcome test={test} revision={entry.candidate.revision} />}
        </>
      )}
    </article>
  );
}

/** A candidate's test sign-in during repair: the identity and whether the conditions admit it; it appoints nobody. */
function TestOutcome({ test, revision }: { test: BrowserSetupTest; revision: string }) {
  if (test.revision !== revision) return <p className="text-warning">The connection changed after the last test sign-in. Test it again.</p>;
  return (
    <p className={test.admitted ? 'text-success' : 'text-danger'}>
      {test.admitted ? 'Test sign-in succeeded' : 'Test sign-in did not satisfy the admission conditions'}:{' '}
      {test.displayName ?? test.email ?? test.subject}.
    </p>
  );
}

function AllowedConnections({ session, busy, change }: { session: BrowserSetupSession; busy: boolean; change: Change }) {
  const [allowed, setAllowed] = useState(() =>
    session.connections.filter((x) => x.connection.allowed).map((x) => x.connection.connectionId),
  );
  const [preferred, setPreferred] = useState(() => session.connections.find((x) => x.connection.preferred)?.connection.connectionId ?? '');
  return (
    <form
      className="grid gap-3 rounded-lg border p-4"
      onSubmit={(event) => {
        event.preventDefault();
        void change((headers) =>
          responseData(
            browserSetSetupAllowedConnections({
              client: browserClient,
              headers,
              body: {
                allowed,
                preferred: preferred && allowed.includes(preferred) ? preferred : null,
                expectedAccessRevision: session.accessRevision,
              },
            }),
          ),
        );
      }}
    >
      <fieldset className="grid gap-2">
        <legend className="mb-1 font-medium">Allowed connections</legend>
        {session.connections.map(({ connection }) => (
          <div key={connection.connectionId} className="flex flex-wrap items-center gap-x-4 gap-y-1">
            <label className="flex items-center gap-2">
              <Checkbox
                checked={allowed.includes(connection.connectionId)}
                onCheckedChange={(checked) =>
                  setAllowed((current) =>
                    checked === true ? [...current, connection.connectionId] : current.filter((x) => x !== connection.connectionId),
                  )
                }
              />
              {connection.name}
            </label>
            <label className="flex items-center gap-2 text-muted-foreground">
              <input
                type="radio"
                name="preferred"
                className="accent-primary"
                checked={preferred === connection.connectionId}
                disabled={!allowed.includes(connection.connectionId)}
                onChange={() => setPreferred(connection.connectionId)}
              />
              Preferred
            </label>
          </div>
        ))}
      </fieldset>
      <Button size="sm" className="w-fit" disabled={busy}>
        Save allowed connections
      </Button>
    </form>
  );
}

function Finished({ outcome }: { outcome: Outcome }) {
  return (
    <div className="grid gap-4">
      <p>{outcome.message}</p>
      <Button asChild size="lg" className="w-fit">
        <a href={outcome.signInUrl}>Sign in to {outcome.workspace}</a>
      </Button>
    </div>
  );
}

function Steps({ children }: { children: ReactNode }) {
  return <ol className="grid gap-6">{children}</ol>;
}

/** A setup step; a finished step shows its result, an upcoming one only its title. */
function Step({
  number,
  title,
  state,
  children,
}: {
  number: number;
  title: string;
  state: 'done' | 'current' | 'upcoming';
  children?: ReactNode;
}) {
  return (
    <li className="grid gap-3 border-t pt-6 first:border-t-0 first:pt-0" aria-current={state === 'current' ? 'step' : undefined}>
      <h2 className={cn('flex items-center gap-3 text-base font-semibold', state === 'upcoming' && 'text-muted-foreground')}>
        <span
          className={cn(
            'grid size-6 shrink-0 place-items-center rounded-full text-sm tabular',
            state === 'done' ? 'bg-success-container text-success' : state === 'current' ? 'bg-primary text-primary-foreground' : 'border',
          )}
        >
          {state === 'done' ? <CheckIcon className="size-3.5" aria-label="Done" /> : number}
        </span>
        {title}
      </h2>
      {state !== 'upcoming' && children && <div className="grid gap-3 pl-9 max-sm:pl-0">{children}</div>}
    </li>
  );
}

function slugOf(name: string) {
  return name
    .toLowerCase()
    .normalize('NFKD')
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^-+/, '')
    .slice(0, 40)
    .replace(/-+$/, '');
}

function time(value: string) {
  return new Date(value).toLocaleTimeString('en-US', { hour: '2-digit', minute: '2-digit' });
}
