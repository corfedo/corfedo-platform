import { useEffect, useId, useState, type ReactNode } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { CheckCircle2Icon, XCircleIcon } from 'lucide-react';
import {
  browserCreateScimCredential,
  browserCreateScimDirectory,
  browserCreateScimHandover,
  browserDetachScimDirectory,
  browserRevokeScimCredential,
  browserSetScimDirectoryState,
  browserWithdrawScimHandover,
  type BrowserScimHandover,
  type BrowserScimCredential,
  type BrowserScimDirectory,
  type BrowserScimDetachment,
  type BrowserScimListedMember,
  type BrowserSignInConnection,
} from '../../api/generated';
import { responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { forgetReturnedSignIn, returnedSignIn, type SignInFailureReason } from '../../app/tenants';
import { offered, useWriteAction } from '../../app/writeAction';
import { Callout, Failure, Loading, Section } from '../../components/Primitives';
import { CopyButton } from '../../components/corfedo/CodeSnippet';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { SettingDialog, SettingRow, SettingRows, SwitchSetting } from '../../components/corfedo/SettingRows';
import { SetupStep } from '../../components/corfedo/SetupSteps';
import { WriteButton } from '../../components/corfedo/WriteButton';
import { formatDateTime } from '../../lib/time';
import { Field } from '../connect/ApiKeyForm';
import { refreshAccess } from '../access/MemberDialogs';
import { SingleSelect, useGroupSource, type Choice } from '../access/Selection';
import { providerOf } from '../access/managed';
import { TestSignInFailure } from '../setup/ConnectionForm';
import { templates } from '../setup/templates';
import { ProvisioningProblems } from './ProvisioningProblems';
import { coverageQuery, detachmentQuery, provisioningPath, provisioningQuery, refreshSignIn, startProof } from './queries';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { NativeSelect, NativeSelectOption } from '@/components/ui/native-select';

/** Why a connection cannot have a directory, from its configuration in use; undefined when it can. */
export function provisioningRefusal(entry: BrowserSignInConnection): string | undefined {
  const working = entry.working?.configuration;
  if (!working) return 'Provisioning is available once the connection is active.';
  if (working.template === 'EntraId' && working.subjectMapping !== 'EntraObjectId')
    return 'Entra ID provisioning needs the Entra object ID as the identity key. Change the identity key of this connection first.';
  if (!['EntraId', 'Okta', 'Authentik', 'Generic'].includes(working.template))
    return `${templates[working.template].label} has no provisioning support.`;
  return undefined;
}

/**
 * Sign-in › connection › Provisioning: the connection's SCIM directory. A draft walks through connecting the identity provider, proving the
 * identity mapping with a sign-in and starting to sync. A syncing directory shows what the provider pushed with Require provisioning as a
 * switch, confirmed against the members it keeps out or lets back in, then the problems the provider ran into, its address and credentials
 * and the groups offered to it. Any directory can be detached after listing what that changes.
 */
export function Provisioning({ entry }: { entry: BrowserSignInConnection }) {
  const scope = useSecurityScope();
  const connectionId = entry.connection.connectionId;
  const query = useQuery(provisioningQuery(scope, connectionId));
  // A proof sign-in that did not complete returns to this page with its reason, shown on this visit only.
  const [failure] = useState(() => {
    const returned = returnedSignIn();
    return returned.path.split(/[?#]/)[0] === provisioningPath(connectionId) ? returned.reason : undefined;
  });
  useEffect(forgetReturnedSignIn, []);
  if (query.isPending) return <Loading>Loading provisioning…</Loading>;
  if (query.isError) return <Failure error={query.error} retry={() => void query.refetch()} />;
  const directory = query.data.directory;
  return directory ? <Directory entry={entry} directory={directory} failure={failure} /> : <NoDirectory entry={entry} />;
}

function NoDirectory({ entry }: { entry: BrowserSignInConnection }) {
  const scope = useSecurityScope();
  const write = useWriteAction('SignInWrite');
  const refusal = provisioningRefusal(entry);
  const create = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserCreateScimDirectory({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { connectionId: entry.connection.connectionId },
          }),
        ),
      ),
    onSettled: () => refreshSignIn(scope),
  });
  return (
    <Section
      title="Provisioning"
      description={`${entry.connection.name} can add members, keep their names up to date and deactivate them through SCIM, without waiting for them to sign in.`}
    >
      <div className="grid gap-4">
        {create.isError && <Failure className="my-0" error={create.error} title="Provisioning was not set up" />}
        {refusal ? (
          <p className="text-muted-foreground">{refusal}</p>
        ) : (
          offered(write) && (
            <div>
              <WriteButton action={write} disabled={create.isPending} onClick={() => create.mutate()}>
                {create.isPending ? 'Setting up…' : 'Set up provisioning'}
              </WriteButton>
            </div>
          )
        )}
      </div>
    </Section>
  );
}

type Shown = { credentialId: string; token: string };

function Directory({
  entry,
  directory,
  failure,
}: {
  entry: BrowserSignInConnection;
  directory: BrowserScimDirectory;
  failure?: SignInFailureReason;
}) {
  const write = useWriteAction('SignInWrite');
  const writable = offered(write);
  const [shown, setShown] = useState<Shown>();
  const connectionId = entry.connection.connectionId;
  const draft = directory.state === 'Draft';
  const proofFailure = failure && (
    <TestSignInFailure
      reason={failure}
      attempt="verification"
      retry={writable ? () => startProof(connectionId, directory.directoryId) : undefined}
    />
  );
  const credentials = <Credentials entry={entry} directory={directory} shown={shown} onShown={setShown} />;
  return (
    <div className="grid gap-8">
      {directory.managesEveryAdministrator && (
        <Callout tone="warning" title="Every administrator is managed by a directory.">
          If the identity provider deactivates them all, nobody can administer this workspace until workspace recovery.
        </Callout>
      )}
      {draft ? (
        <>
          <p className="text-muted-foreground">
            Provisioning is a draft. The identity provider can send users, which wait here without becoming members.
          </p>
          <SetupStep
            number={1}
            title="Connect the identity provider"
            description={`Enter the address and a credential in the provisioning settings of ${providerOf(directory)}.`}
          >
            <Address url={directory.url} />
            {credentials}
          </SetupStep>
          <SetupStep
            number={2}
            title="Prove the identity mapping"
            description={`Assign yourself to the application and wait until the provider sends your user. Then sign in through ${entry.connection.name}. Your sign-in must reach that user.`}
          >
            {proofFailure}
            <Proof directory={directory} />
            {writable && (
              <div>
                <WriteButton
                  action={write}
                  variant={directory.proofCurrent ? 'outline' : 'default'}
                  onClick={() => startProof(connectionId, directory.directoryId)}
                >
                  {directory.lastProof ? 'Sign in again' : 'Sign in to prove'}
                </WriteButton>
              </div>
            )}
          </SetupStep>
          <SetupStep
            number={3}
            title="Start syncing"
            description="Staged users become members, and the provider manages their access from then on. Groups arrive once syncing starts."
          >
            <StartSyncing entry={entry} directory={directory} />
          </SetupStep>
          <ProvisioningProblems directory={directory} />
        </>
      ) : (
        <>
          <Status entry={entry} directory={directory} />
          <ProvisioningProblems directory={directory} />
          <Section title="Identity provider settings" className="mb-0">
            <div className="grid gap-4">
              <Address url={directory.url} />
              {credentials}
            </div>
          </Section>
          <Handovers entry={entry} directory={directory} />
        </>
      )}
      <Detach entry={entry} directory={directory} />
    </div>
  );
}

const count = (value: number | string, noun: string) => `${Number(value).toLocaleString('en-US')} ${noun}${Number(value) === 1 ? '' : 's'}`;
const plural = (value: number | string, one: string, many: string) => (Number(value) === 1 ? one : many);

function Row({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="grid gap-x-4 gap-y-1 py-2.5 sm:grid-cols-[10rem_minmax(0,1fr)]">
      <dt className="text-muted-foreground">{label}</dt>
      <dd className="min-w-0">{children}</dd>
    </div>
  );
}

function Address({ url }: { url: string }) {
  return (
    <div className="grid gap-1">
      <span className="font-medium">SCIM address</span>
      <div className="flex min-w-0 items-center gap-2 rounded-md border bg-muted px-3 py-1.5">
        <code className="min-w-0 flex-1 break-all font-mono text-sm">{url}</code>
        <CopyButton text={url} label="Copy SCIM address" iconOnly />
      </div>
    </div>
  );
}

const working = (credential: BrowserScimCredential, now: number) =>
  !credential.revokedAt && (!credential.expiresAt || new Date(credential.expiresAt).getTime() > now);

/** The directory's credentials: a new one's token once, creation or rotation, and revocation. */
function Credentials({
  entry,
  directory,
  shown,
  onShown,
}: {
  entry: BrowserSignInConnection;
  directory: BrowserScimDirectory;
  shown?: Shown;
  onShown: (shown?: Shown) => void;
}) {
  const scope = useSecurityScope();
  const write = useWriteAction('SignInWrite');
  const writable = offered(write);
  const [panel, setPanel] = useState<'rotate' | { revoke: BrowserScimCredential }>();
  const path = { connectionId: entry.connection.connectionId, directoryId: directory.directoryId };
  const create = useMutation({
    mutationFn: (previousExpiresInDays?: number) =>
      scope.run((signal) =>
        responseData(
          browserCreateScimCredential({ client: scope.client, signal, headers: scope.headers, path, body: { previousExpiresInDays } }),
        ),
      ),
    onSuccess: (result) => {
      onShown({ credentialId: result.credentialId, token: result.token });
      setPanel(undefined);
    },
    onSettled: () => refreshSignIn(scope),
  });
  const now = Date.now();
  const active = directory.credentials.filter((x) => working(x, now));
  return (
    <div className="grid gap-3">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <span className="font-medium">Credentials</span>
        {writable &&
          (active.length === 0 ? (
            <WriteButton action={write} variant="outline" size="sm" disabled={create.isPending} onClick={() => create.mutate(undefined)}>
              {create.isPending ? 'Creating…' : 'Create credential'}
            </WriteButton>
          ) : (
            active.length === 1 && (
              <WriteButton action={write} variant="outline" size="sm" onClick={() => setPanel('rotate')}>
                Rotate credential
              </WriteButton>
            )
          ))}
      </div>
      {create.isError && panel === undefined && <Failure className="my-0" error={create.error} title="The credential was not created" />}
      {shown && (
        <div role="status" className="grid gap-2 rounded-lg bg-success-container px-4 py-3">
          <p>
            <strong className="font-semibold">Copy the new credential now.</strong> It is not shown again.
          </p>
          <div className="flex min-w-0 items-center gap-2 rounded-md border bg-card px-3 py-1.5">
            <code className="min-w-0 flex-1 break-all font-mono text-sm">{shown.token}</code>
            <CopyButton text={shown.token} label="Copy credential" iconOnly />
          </div>
          <Button variant="ghost" size="sm" className="w-fit" onClick={() => onShown(undefined)}>
            Done
          </Button>
        </div>
      )}
      {directory.credentials.length === 0 ? (
        <p className="text-muted-foreground">No credential yet. The provider needs one to send requests.</p>
      ) : (
        <ul className="divide-y border-y">
          {directory.credentials.map((credential) => (
            <li key={credential.credentialId} className="flex flex-wrap items-center justify-between gap-x-4 gap-y-1 py-2.5">
              <span className="grid gap-0.5">
                <span>Created {formatDateTime(credential.createdAt)}</span>
                <span className="text-muted-foreground">{credentialState(credential, now)}</span>
              </span>
              {writable && !credential.revokedAt && working(credential, now) && (
                <WriteButton action={write} variant="ghost" size="sm" onClick={() => setPanel({ revoke: credential })}>
                  Revoke
                </WriteButton>
              )}
            </li>
          ))}
        </ul>
      )}
      {panel === 'rotate' && (
        <Rotate
          pending={create.isPending}
          error={create.error}
          onRotate={(days) => create.mutate(days)}
          onClose={() => {
            create.reset();
            setPanel(undefined);
          }}
        />
      )}
      {panel && panel !== 'rotate' && (
        <Revoke entry={entry} directory={directory} credential={panel.revoke} onClose={() => setPanel(undefined)} />
      )}
    </div>
  );
}

function credentialState(credential: BrowserScimCredential, now: number) {
  if (credential.revokedAt) return `Revoked ${formatDateTime(credential.revokedAt)}`;
  const used = credential.lastUsedAt ? `Last used ${formatDateTime(credential.lastUsedAt)}` : 'Not used yet';
  if (!credential.expiresAt) return used;
  return new Date(credential.expiresAt).getTime() > now
    ? `${used} · Stops working ${formatDateTime(credential.expiresAt)}`
    : `Stopped working ${formatDateTime(credential.expiresAt)}`;
}

const overlaps = [
  { days: 0, label: 'At once' },
  { days: 1, label: 'After 1 day' },
  { days: 7, label: 'After 7 days' },
  { days: 30, label: 'After 30 days' },
];

function Rotate({
  pending,
  error,
  onRotate,
  onClose,
}: {
  pending: boolean;
  error: unknown;
  onRotate: (days: number) => void;
  onClose: () => void;
}) {
  const write = useWriteAction('SignInWrite');
  const id = useId();
  const [days, setDays] = useState(7);
  return (
    <SettingDialog
      title="Rotate credential"
      action="Create credential"
      pendingAction="Creating…"
      write={write}
      pending={pending}
      error={error ?? undefined}
      errorTitle="The credential was not created"
      onSubmit={() => onRotate(days)}
      onClose={onClose}
      description="A new credential is created. Enter it at the identity provider before the current one stops working."
    >
      <Field id={`${id}-overlap`} label="The current credential stops working">
        <NativeSelect id={`${id}-overlap`} value={days} onChange={(event) => setDays(Number(event.target.value))}>
          {overlaps.map((option) => (
            <NativeSelectOption key={option.days} value={option.days}>
              {option.label}
            </NativeSelectOption>
          ))}
        </NativeSelect>
      </Field>
    </SettingDialog>
  );
}

function Revoke({
  entry,
  directory,
  credential,
  onClose,
}: {
  entry: BrowserSignInConnection;
  directory: BrowserScimDirectory;
  credential: BrowserScimCredential;
  onClose: () => void;
}) {
  const scope = useSecurityScope();
  const write = useWriteAction('SignInWrite');
  const revoke = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserRevokeScimCredential({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: {
              connectionId: entry.connection.connectionId,
              directoryId: directory.directoryId,
              credentialId: credential.credentialId,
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
    <ConfirmDialog
      write={write}
      title="Revoke this credential?"
      description={<p>Requests with it fail at once. Provisioning stops until the identity provider has a working credential.</p>}
      action="Revoke"
      pendingAction="Revoking…"
      destructive
      pending={revoke.isPending}
      error={revoke.error ?? undefined}
      errorTitle="The credential was not revoked"
      onConfirm={() => revoke.mutate()}
      onClose={onClose}
    />
  );
}

/** The latest proof sign-in and what it showed. */
function Proof({ directory }: { directory: BrowserScimDirectory }) {
  const proof = directory.lastProof;
  if (!proof) return null;
  const line =
    directory.proofCurrent && proof.matched
      ? { ok: true, text: 'Your sign-in reached your provisioned user. The identity mapping is proven.' }
      : proof.matched
        ? { ok: false, text: 'The connection changed after this sign-in. Sign in again.' }
        : {
            ok: false,
            text: 'No provisioned user has the identity of this sign-in. Check that the provider has sent your user, then sign in again.',
          };
  return (
    <div className="grid gap-3">
      <dl className="divide-y border-y">
        <Row label="Signed in">{formatDateTime(proof.at)}</Row>
        <Row label="Subject">
          <span className="break-all font-mono text-code">{proof.subject}</span>
        </Row>
      </dl>
      <p className="flex items-start gap-2">
        {line.ok ? (
          <CheckCircle2Icon className="mt-0.5 size-4 shrink-0 text-success" aria-hidden="true" />
        ) : (
          <XCircleIcon className="mt-0.5 size-4 shrink-0 text-danger" aria-hidden="true" />
        )}
        {line.text}
      </p>
    </div>
  );
}

function StartSyncing({ entry, directory }: { entry: BrowserSignInConnection; directory: BrowserScimDirectory }) {
  const scope = useSecurityScope();
  const write = useWriteAction('SignInWrite');
  const start = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserSetScimDirectoryState({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { connectionId: entry.connection.connectionId, directoryId: directory.directoryId },
            body: { expectedRevision: directory.revision, state: 'Syncing' },
          }),
        ),
      ),
    onSettled: () => refreshSignIn(scope),
  });
  const staged = Number(directory.stagedUsers);
  return (
    <div className="grid gap-3">
      {start.isError && <Failure className="my-0" error={start.error} title="Syncing did not start" />}
      <div className="flex flex-wrap items-center gap-x-4 gap-y-2">
        {offered(write) && (
          <WriteButton
            action={write}
            variant={directory.proofCurrent ? 'default' : 'outline'}
            disabled={!directory.proofCurrent || start.isPending}
            onClick={() => start.mutate()}
            aria-describedby="scim-start-reason"
          >
            {start.isPending ? 'Starting…' : 'Start syncing'}
          </WriteButton>
        )}
        <p id="scim-start-reason" className="text-muted-foreground">
          {directory.proofCurrent
            ? `${count(staged, 'staged user')} ${staged === 1 ? 'is' : 'are'} waiting.`
            : 'Available once a sign-in proves the identity mapping.'}
        </p>
      </div>
    </div>
  );
}

/**
 * What the provider pushed and Require provisioning: the switch shows the saved state and opens the confirmation, which lists the members
 * requiring keeps out or stopping lets back in.
 */
function Status({ entry, directory }: { entry: BrowserSignInConnection; directory: BrowserScimDirectory }) {
  const write = useWriteAction('SignInWrite');
  const [confirming, setConfirming] = useState(false);
  const provider = providerOf(directory);
  const required = directory.state === 'Required';
  const unprovisioned = Number(directory.unprovisionedMembers);
  const inactive = Number(directory.inactiveUsers);
  return (
    <Section
      title={`Syncing with ${provider}`}
      className="mb-0"
      description={directory.lastRequestAt ? `Last request ${formatDateTime(directory.lastRequestAt)}` : 'No requests yet'}
    >
      <SettingRows>
        <SettingRow
          name={`Users from ${provider}`}
          value={`${count(directory.users, 'user')}${inactive > 0 ? `, ${inactive.toLocaleString('en-US')} deactivated` : ''}`}
        />
        <SettingRow name="Managed members" value={count(directory.managedMembers, 'member')} />
        <SettingRow
          name="Not provisioned"
          value={count(unprovisioned, 'member')}
          action={
            unprovisioned > 0 && (
              <Button asChild variant="outline" size="sm">
                <Link to="/settings/members" search={{ status: 'not_provisioned' }} aria-label="View members who are not provisioned">
                  View
                </Link>
              </Button>
            )
          }
        />
        <SwitchSetting
          name="Require provisioning"
          checked={required}
          write={write}
          onRequest={offered(write) ? () => setConfirming(true) : undefined}
          value={`Only people ${provider} provisions can use the workspace.`}
        />
      </SettingRows>
      {confirming && <ConfirmRequirement entry={entry} directory={directory} onClose={() => setConfirming(false)} />}
    </Section>
  );
}

function ConfirmRequirement({
  entry,
  directory,
  onClose,
}: {
  entry: BrowserSignInConnection;
  directory: BrowserScimDirectory;
  onClose: () => void;
}) {
  const scope = useSecurityScope();
  const write = useWriteAction('SignInWrite');
  const connectionId = entry.connection.connectionId;
  const coverage = useQuery(coverageQuery(scope, connectionId, directory.directoryId));
  const require = directory.state !== 'Required';
  const change = useMutation({
    mutationFn: (expectedAccessRevision?: string) =>
      scope.run((signal) =>
        responseData(
          browserSetScimDirectoryState({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { connectionId, directoryId: directory.directoryId },
            body: { expectedRevision: directory.revision, state: require ? 'Required' : 'Syncing', expectedAccessRevision },
          }),
        ),
      ),
    onSuccess: onClose,
    onSettled: () => refreshSignIn(scope),
  });
  const members = coverage.data?.members ?? [];
  const description = coverage.isPending ? (
    <Loading>Loading members…</Loading>
  ) : coverage.isError ? (
    <Failure className="my-0" error={coverage.error} retry={() => void coverage.refetch()} />
  ) : require ? (
    <p>
      {members.length === 0
        ? `Every member who signs in through ${entry.connection.name} is provisioned. Nobody loses access.`
        : `${count(members.length, 'member')} lose${members.length === 1 ? 's' : ''} access until the provider provisions them. They stay members and sign in again once provisioned.`}
    </p>
  ) : (
    <p>
      {members.length === 0
        ? 'Members who are not provisioned can join again by signing in.'
        : `${count(members.length, 'member')} who ${plural(members.length, 'is', 'are')} not provisioned can use the workspace again after signing in again.`}
    </p>
  );
  return (
    <ConfirmDialog
      write={write}
      title={require ? 'Require provisioning?' : 'Stop requiring provisioning?'}
      description={description}
      action={require ? 'Require provisioning' : 'Stop requiring'}
      pendingAction={require ? 'Requiring…' : 'Stopping…'}
      destructive={require && members.length > 0}
      pending={change.isPending}
      ready={coverage.isSuccess && !coverage.isFetching}
      error={change.error ?? undefined}
      errorTitle={require ? 'Provisioning is not required' : 'Provisioning is still required'}
      onConfirm={() => change.mutate(require ? coverage.data?.accessRevision : undefined)}
      onClose={onClose}
    >
      {members.length > 0 && <ListedMembers label="Members who are not provisioned" members={members} />}
    </ConfirmDialog>
  );
}

function ListedMembers({ label, members }: { label: string; members: BrowserScimListedMember[] }) {
  return (
    <ul aria-label={label} className="max-h-48 divide-y overflow-y-auto border-y">
      {members.map((member) => (
        <li key={member.actorId} className="flex items-center justify-between gap-3 py-2">
          <span className="min-w-0 truncate">{member.displayName ?? 'Unnamed member'}</span>
          {member.administrator && <Badge variant="outline">Administrator</Badge>}
        </li>
      ))}
    </ul>
  );
}

/**
 * Groups offered to the directory: an existing group the identity provider takes over in place, with its permissions and repository access,
 * when it first sends a group with the same name or Entra object ID.
 */
function Handovers({ entry, directory }: { entry: BrowserSignInConnection; directory: BrowserScimDirectory }) {
  const write = useWriteAction('SignInWrite');
  const [panel, setPanel] = useState<'offer' | { withdraw: BrowserScimHandover }>();
  const writable = offered(write);
  return (
    <Section
      title="Groups offered to the directory"
      className="mb-0"
      description="The identity provider takes an offered group over when it first sends a group with the same name or object ID. The group keeps its permissions and repository access, and its members become the provider’s."
      actions={
        writable && (
          <WriteButton action={write} variant="outline" onClick={() => setPanel('offer')}>
            Offer a group
          </WriteButton>
        )
      }
    >
      {directory.handovers.length === 0 ? (
        <p className="text-muted-foreground">No group is offered.</p>
      ) : (
        <ul className="divide-y border-y">
          {directory.handovers.map((handover) => (
            <li key={handover.groupId} className="flex flex-wrap items-center justify-between gap-x-4 gap-y-1 py-2.5">
              <span className="grid gap-0.5">
                <span className="font-medium">{handover.groupName}</span>
                <span className="text-muted-foreground">
                  {handover.match === 'ObjectId' ? `By object ID ${handover.externalId}` : 'By name'} · Offered{' '}
                  {formatDateTime(handover.createdAt)}
                </span>
              </span>
              {writable && (
                <WriteButton action={write} variant="ghost" size="sm" onClick={() => setPanel({ withdraw: handover })}>
                  Withdraw
                </WriteButton>
              )}
            </li>
          ))}
        </ul>
      )}
      {panel === 'offer' && <OfferGroup entry={entry} directory={directory} onClose={() => setPanel(undefined)} />}
      {panel && panel !== 'offer' && (
        <WithdrawHandover entry={entry} directory={directory} handover={panel.withdraw} onClose={() => setPanel(undefined)} />
      )}
    </Section>
  );
}

function OfferGroup({
  entry,
  directory,
  onClose,
}: {
  entry: BrowserSignInConnection;
  directory: BrowserScimDirectory;
  onClose: () => void;
}) {
  const scope = useSecurityScope();
  const write = useWriteAction('SignInWrite');
  const groups = useGroupSource();
  const [group, setGroup] = useState<Choice>();
  const offeredIds = new Set(directory.handovers.map((x) => x.groupId));
  const offer = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserCreateScimHandover({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { connectionId: entry.connection.connectionId, directoryId: directory.directoryId },
            body: { groupId: group!.id },
          }),
        ),
      ),
    onSuccess: () => {
      refreshAccess(scope);
      onClose();
    },
  });
  return (
    <SettingDialog
      title="Offer a group"
      wide
      action="Offer group"
      pendingAction="Offering…"
      write={write}
      ready={!!group}
      pending={offer.isPending}
      error={offer.error ?? undefined}
      errorTitle="The group was not offered"
      onSubmit={() => offer.mutate()}
      onClose={onClose}
      description="Pick a manual group or a group from sign-in. A group whose sign-in value is the Entra object ID of a group is matched by that ID, any other by its name."
    >
      <SingleSelect
        label="Group"
        source={groups}
        value={group}
        onChange={setGroup}
        mark={(choice) => (offeredIds.has(choice.id) ? { label: 'Already offered', disabled: true } : undefined)}
      />
    </SettingDialog>
  );
}

function WithdrawHandover({
  entry,
  directory,
  handover,
  onClose,
}: {
  entry: BrowserSignInConnection;
  directory: BrowserScimDirectory;
  handover: BrowserScimHandover;
  onClose: () => void;
}) {
  const scope = useSecurityScope();
  const write = useWriteAction('SignInWrite');
  const withdraw = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserWithdrawScimHandover({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { connectionId: entry.connection.connectionId, directoryId: directory.directoryId, groupId: handover.groupId },
          }),
        ),
      ),
    onSuccess: () => {
      refreshAccess(scope);
      onClose();
    },
  });
  return (
    <ConfirmDialog
      write={write}
      title={`Withdraw the offer of ${handover.groupName}?`}
      description={<p>The identity provider can no longer take the group over. A group it sends with the same name is refused.</p>}
      action="Withdraw"
      pendingAction="Withdrawing…"
      pending={withdraw.isPending}
      error={withdraw.error ?? undefined}
      errorTitle="The offer was not withdrawn"
      onConfirm={() => withdraw.mutate()}
      onClose={onClose}
    />
  );
}

/** Detaching the directory, confirmed against what it changes for members and groups. */
function Detach({ entry, directory }: { entry: BrowserSignInConnection; directory: BrowserScimDirectory }) {
  const write = useWriteAction('SignInWrite');
  const [confirming, setConfirming] = useState(false);
  if (!offered(write)) return null;
  return (
    <Section
      title="Detach provisioning"
      className="mb-0"
      description={`${entry.connection.name} stops managing members and groups. Administrators manage them in Corfedo afterwards. Its credentials stop working.`}
      actions={
        <WriteButton action={write} variant="destructive" onClick={() => setConfirming(true)}>
          Detach
        </WriteButton>
      }
    >
      {confirming && <ConfirmDetach entry={entry} directory={directory} onClose={() => setConfirming(false)} />}
    </Section>
  );
}

function ConfirmDetach({
  entry,
  directory,
  onClose,
}: {
  entry: BrowserSignInConnection;
  directory: BrowserScimDirectory;
  onClose: () => void;
}) {
  const scope = useSecurityScope();
  const write = useWriteAction('SignInWrite');
  const connectionId = entry.connection.connectionId;
  const detachment = useQuery(detachmentQuery(scope, connectionId, directory.directoryId));
  const detach = useMutation({
    mutationFn: (expectedAccessRevision: string) =>
      scope.run((signal) =>
        responseData(
          browserDetachScimDirectory({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { connectionId, directoryId: directory.directoryId },
            body: { expectedRevision: directory.revision, expectedAccessRevision },
          }),
        ),
      ),
    onSuccess: onClose,
    onSettled: () => refreshSignIn(scope),
  });
  const listed = detachment.data;
  const description = detachment.isPending ? (
    <Loading>Loading what changes…</Loading>
  ) : detachment.isError ? (
    <Failure className="my-0" error={detachment.error} retry={() => void detachment.refetch()} />
  ) : (
    <p>
      {Number(listed!.managedMembers) === 0
        ? `${entry.connection.name} manages no members.`
        : `Administrators will manage the ${count(listed!.managedMembers, 'member')} that ${entry.connection.name} manages now.`}{' '}
      Its credentials stop working at once. Turn off provisioning in {providerOf(directory)} too.
    </p>
  );
  return (
    <ConfirmDialog
      write={write}
      title="Detach provisioning?"
      description={description}
      action="Detach"
      pendingAction="Detaching…"
      destructive
      pending={detach.isPending}
      ready={detachment.isSuccess && !detachment.isFetching}
      error={detach.error ?? undefined}
      errorTitle="Provisioning is still attached"
      onConfirm={() => listed && detach.mutate(listed.accessRevision)}
      onClose={onClose}
    >
      {listed && <DetachmentLists detachment={listed} />}
    </ConfirmDialog>
  );
}

function DetachmentLists({ detachment }: { detachment: BrowserScimDetachment }) {
  const parts = [
    {
      label: 'Become suspended',
      text: 'Deactivated in the identity provider. They are suspended in Corfedo until an administrator restores them.',
      members: detachment.suspended,
    },
    {
      label: 'Regain access',
      text: 'Kept out because they were not provisioned. They can use the workspace after signing in again.',
      members: detachment.restored,
    },
    {
      label: 'Stay removed',
      text: 'Deleted in the identity provider. They can join again only after an administrator allows it.',
      members: detachment.removed,
    },
  ].filter((x) => x.members.length > 0);
  return (
    <div className="grid gap-4">
      {parts.map((part) => (
        <div key={part.label} className="grid gap-1">
          <span className="font-medium">
            {part.label} ({part.members.length})
          </span>
          <p className="text-muted-foreground">{part.text}</p>
          <ListedMembers label={part.label} members={part.members} />
        </div>
      ))}
      {detachment.groups.length > 0 && (
        <div className="grid gap-1">
          <span className="font-medium">Become manual groups ({detachment.groups.length})</span>
          <p className="text-muted-foreground">They keep their members and access. Administrators change them afterwards.</p>
          <ul aria-label="Become manual groups" className="max-h-48 divide-y overflow-y-auto border-y">
            {detachment.groups.map((group) => (
              <li key={group.groupId} className="py-2">
                {group.name}
              </li>
            ))}
          </ul>
        </div>
      )}
    </div>
  );
}
