import { useEffect, useId, useRef, useState, type FormEvent } from 'react';
import { keepPreviousData, useInfiniteQuery, useMutation, useQuery } from '@tanstack/react-query';
import { Link, useNavigate } from '@tanstack/react-router';
import { EllipsisIcon, PlusIcon } from 'lucide-react';
import {
  browserChangeServiceAccount,
  browserCreateServiceAccount,
  browserCreateServiceAccountApiKey,
  browserRevokeClientConnection,
  type BrowserClientConnection,
  type BrowserServiceAccount,
  type BrowserServiceAccountChange,
} from '../../api/generated';
import { BrowserError, nameFailure, responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { offered, useWriteAction } from '../../app/writeAction';
import { useHandoff } from '../../app/handoff';
import { Failure, Loading, PageTitle, Section } from '../../components/Primitives';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { useDialog } from '../../components/corfedo/dialogs';
import { SectionChange, SettingDialog, useSettingDialog, type SettingDialogClose } from '../../components/corfedo/SettingRows';
import { WriteButton } from '../../components/corfedo/WriteButton';
import { DataTable, RowLink, cellLine, cellLink } from '../../components/corfedo/DataTable';
import { Pager, useCursorTrail, useSectionPages } from '../../components/corfedo/Pager';
import type { CursorSearch } from '../../routes/search';
import { formatDate } from '../../lib/time';
import { ApiKeyForm, Field, type ApiKeyDraft } from '../connect/ApiKeyForm';
import { connectionName, revokeConsequence } from '../connect/connections';
import { KeyFileDownload } from '../connect/KeyFileDownload';
import { buildKeyFile, creationBody, generateApiKey, keyFileName, type KeyFile } from '../connect/keyFile';
import { clientAgentStatusQuery, useWorkspaceNetworks } from '../settings/queries';
import { KeyNetworksDialog, keyNetworksSummary } from '../connect/KeyNetworks';
import { apiKeyPolicyQuery, memberConnectionsQuery, memberQuery, memberRepositoryAccessAllQuery, tenantQuery } from '../access/queries';
import { useRepositorySource, MultiSelect, type Choice } from '../access/Selection';
import {
  accessMode,
  accessModeHints,
  accessModeLabels,
  refreshServiceAccounts,
  rolesOf,
  serviceKeyPolicy,
  type AccessMode,
} from './queries';
import { serviceAccountQuery, serviceAccountsQuery } from './queries';
import { Badge } from '@/components/ui/badge';
import { cn } from '@/lib/utils';
import { Button } from '@/components/ui/button';
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuTrigger } from '@/components/ui/dropdown-menu';
import { Input } from '@/components/ui/input';
import { RadioGroup, RadioGroupItem } from '@/components/ui/radio-group';
import { Textarea } from '@/components/ui/textarea';
import { repositoryParam } from '../repositories/address';

/*
 * Service accounts: programs that use API keys, with their own access.
 * They are disabled, not deleted, because runs and audit records name them.
 */

const trail = (
  <Link to="/settings/service-accounts" className="hover:underline">
    Service accounts
  </Link>
);
const usePermissions = () => useQuery(tenantQuery(useSecurityScope())).data?.permissions ?? [];
const repositoriesText = (account: BrowserServiceAccount) =>
  accessMode(account) === 'selected' ? `${account.repositoryReaderIds.length}` : 'All';

/** `/settings/service-accounts`: the workspace's service accounts, with the page cursor in the URL. */
export function ServiceAccountsPage({ search }: { search: CursorSearch }) {
  const scope = useSecurityScope();
  const writable = offered(useWriteAction('ServiceAccountsWrite'));
  const navigate = useNavigate({ from: '/settings/service-accounts' });
  const query = useQuery({ ...serviceAccountsQuery(scope, search.cursor), placeholderData: keepPreviousData });
  const pager = useCursorTrail(search.cursor, null, (cursor) => void navigate({ search: { cursor } }));
  const next = query.data?.nextCursor;
  const rows = query.data?.serviceAccounts;
  return (
    <>
      <PageTitle
        title="Service accounts"
        actions={
          writable && (
            <Button asChild>
              <Link to="/settings/service-accounts/new">
                <PlusIcon aria-hidden="true" />
                Create service account
              </Link>
            </Button>
          )
        }
      >
        Programs that use Corfedo with API keys, each with its own access.
      </PageTitle>
      <DataTable
        caption="Service accounts"
        rows={rows}
        rowKey={(account) => account.actorId}
        empty="This workspace has no service accounts."
        pending={
          query.isError ? <Failure error={query.error} retry={() => void query.refetch()} /> : <Loading>Loading service accounts…</Loading>
        }
        columns={[
          {
            header: 'Service account',
            primary: true,
            cell: (account) => (
              <>
                <span className={cellLine} title={account.name}>
                  <RowLink to="/settings/service-accounts/$actorId" params={{ actorId: account.actorId }} className="font-medium">
                    {account.name}
                  </RowLink>
                </span>
                {account.description && (
                  <span className={cn(cellLine, 'text-xs text-muted-foreground')} title={account.description}>
                    {account.description}
                  </span>
                )}
              </>
            ),
          },
          { header: 'Status', width: '7rem', cell: (account) => <StateBadge account={account} /> },
          { header: 'Access', width: '15rem', cell: (account) => accessModeLabels[accessMode(account)] },
          { header: 'Repositories', width: '8rem', type: 'number', cell: repositoriesText },
          { header: 'API keys', width: '7rem', type: 'number', cell: (account) => account.keyCount },
          { header: 'Created', width: '8rem', type: 'date', cell: (account) => formatDate(account.createdAt) },
        ]}
        footer={rows && <Pager next={next ? () => pager.next(next) : undefined} previous={pager.previous} first={pager.first} />}
      />
    </>
  );
}

const StateBadge = ({ account }: { account: BrowserServiceAccount }) => (
  <Badge variant={account.state === 'Active' ? 'success' : 'warning'}>{account.state}</Badge>
);

/** The access choice of a service account: Admin or Reader everywhere, or Reader on chosen repositories. */
function AccessFields({
  mode,
  onMode,
  chosen,
  onChosen,
  kept,
}: {
  mode: AccessMode;
  onMode: (mode: AccessMode) => void;
  chosen: Choice[];
  onChosen: (chosen: Choice[]) => void;
  kept?: number;
}) {
  const repositories = useRepositorySource();
  return (
    <fieldset className="grid gap-4">
      <legend className="mb-2 font-medium">Access</legend>
      <RadioGroup value={mode} onValueChange={(value) => onMode(value as AccessMode)} aria-label="Access" className="gap-3">
        {(Object.keys(accessModeLabels) as AccessMode[]).map((value) => (
          <label key={value} className="flex cursor-pointer items-start gap-2.5">
            <RadioGroupItem value={value} className="mt-0.5" />
            <span className="grid gap-0.5">
              <span className="font-medium">{accessModeLabels[value]}</span>
              <span className="text-muted-foreground">{accessModeHints[value]}</span>
            </span>
          </label>
        ))}
      </RadioGroup>
      {mode === 'selected' && <MultiSelect label="Repositories" source={repositories} value={chosen} onChange={onChosen} />}
      {kept !== undefined && kept > 0 && (
        <p className="text-muted-foreground">
          {kept === 1 ? 'One more repository you do not administer keeps' : `${kept} more repositories you do not administer keep`} its
          Reader role.
        </p>
      )}
    </fieldset>
  );
}

export function NewServiceAccountPage() {
  const write = useWriteAction();
  const scope = useSecurityScope();
  const navigate = useNavigate();
  const id = useId();
  const [name, setName] = useState('');
  const [description, setDescription] = useState('');
  const [mode, setMode] = useState<AccessMode>('selected');
  const [chosen, setChosen] = useState<Choice[]>([]);
  const [attempted, setAttempted] = useState(false);
  const create = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserCreateServiceAccount({
            client: scope.client,
            signal,
            headers: scope.headers,
            body: {
              name: name.trim(),
              description: description.trim() || null,
              tenantRoles: rolesOf(mode),
              repositoryReaderIds: mode === 'selected' ? chosen.map((x) => x.id) : [],
            },
          }),
        ),
      ),
    onSuccess: async (result) => {
      await navigate({
        to: '/settings/service-accounts/$actorId',
        params: { actorId: result.actorId },
        state: { serviceAccountCreated: 'Service account created. Create an API key so a program can use it.' },
      });
      refreshServiceAccounts(scope);
    },
  });
  const failure = nameFailure(create.error);
  const nameError = attempted && !name.trim() ? 'Enter a name.' : failure.name;
  const submit = (event: FormEvent) => {
    event.preventDefault();
    setAttempted(true);
    if (name.trim()) create.mutate();
  };
  return (
    <>
      <PageTitle title="Create service account" trail={trail} />
      <form noValidate onSubmit={submit} className="grid max-w-3xl gap-6">
        <Field id={`${id}-name`} label="Name" error={nameError}>
          <Input
            id={`${id}-name`}
            value={name}
            onChange={(event) => setName(event.target.value)}
            maxLength={100}
            autoComplete="off"
            aria-invalid={!!nameError}
            className="max-w-[30rem]"
          />
        </Field>
        <Field id={`${id}-description`} label="Description (optional)">
          <Textarea
            id={`${id}-description`}
            value={description}
            onChange={(event) => setDescription(event.target.value)}
            maxLength={500}
            rows={3}
          />
        </Field>
        <AccessFields mode={mode} onMode={setMode} chosen={chosen} onChosen={setChosen} />
        {failure.other != null && <Failure className="my-0" error={failure.other} title="The service account was not created" />}
        <div className="flex flex-wrap gap-2">
          <WriteButton action={write} type="submit" disabled={create.isPending}>
            {create.isPending ? 'Creating…' : 'Create service account'}
          </WriteButton>
          <Button asChild variant="outline">
            <Link to="/settings/service-accounts">Cancel</Link>
          </Button>
        </div>
      </form>
    </>
  );
}

export function ServiceAccountPage({ actorId }: { actorId: string }) {
  const scope = useSecurityScope();
  const query = useQuery(serviceAccountQuery(scope, actorId));
  if (query.isPending)
    return (
      <>
        <PageTitle title="Service account" trail={trail} />
        <Loading>Loading service account…</Loading>
      </>
    );
  if (query.isError)
    return (
      <>
        <PageTitle title="Service account" trail={trail} />
        <Failure error={query.error} retry={() => void query.refetch()} />
      </>
    );
  return <ServiceAccount account={query.data} />;
}

type Panel = 'edit' | 'state';

function ServiceAccount({ account }: { account: BrowserServiceAccount }) {
  const permissions = usePermissions();
  const created = useHandoff('serviceAccountCreated');
  const writable = offered(useWriteAction('ServiceAccountsWrite'));
  const keysWritable = offered(useWriteAction('ClientApplicationsWrite'));
  const dialog = useDialog<Panel>();
  const [creatingKey, setCreatingKey] = useState(false);
  const keyTrigger = useRef<HTMLButtonElement>(null);
  return (
    <>
      <PageTitle
        title={account.name}
        page={`${account.name} · Service accounts`}
        trail={trail}
        actions={
          writable && (
            <>
              {account.state === 'Active' && (
                <Button ref={keyTrigger} variant="outline" aria-expanded={creatingKey} onClick={() => setCreatingKey(true)}>
                  <PlusIcon aria-hidden="true" />
                  Create API key
                </Button>
              )}
              <DropdownMenu>
                <DropdownMenuTrigger asChild>
                  <Button variant="ghost" size="icon" aria-label={`More actions for ${account.name}`}>
                    <EllipsisIcon />
                  </Button>
                </DropdownMenuTrigger>
                <DropdownMenuContent align="end" onCloseAutoFocus={dialog.menuClosed}>
                  <DropdownMenuItem onSelect={() => dialog.choose('edit')}>Edit</DropdownMenuItem>
                  <DropdownMenuItem onSelect={() => dialog.choose('state')}>
                    {account.state === 'Active' ? 'Disable' : 'Enable'}
                  </DropdownMenuItem>
                </DropdownMenuContent>
              </DropdownMenu>
            </>
          )
        }
      >
        <span className="inline-flex flex-wrap items-center gap-x-2 gap-y-1">
          {account.description && <span>{account.description}</span>}
          <StateBadge account={account} />
        </span>
      </PageTitle>
      {created && (
        <p role="status" className="mb-4 text-muted-foreground">
          {created}
        </p>
      )}

      <AccessSection account={account} writable={writable} />
      {permissions.includes('MembersRead') && <GroupsSection account={account} />}
      <KeysSection
        account={account}
        writable={keysWritable}
        creating={creatingKey}
        onCreated={() => {
          setCreatingKey(false);
          requestAnimationFrame(() => keyTrigger.current?.focus());
        }}
      />

      {dialog.shown === 'edit' && <EditServiceAccount account={account} onClose={dialog.close} />}
      {dialog.shown === 'state' && <ChangeState account={account} onClose={dialog.close} />}
    </>
  );
}

/** The repositories where the account is a Reader and that the caller administers, loaded in full; the others are counted. */
function useReaderRepositories(account: BrowserServiceAccount) {
  const scope = useSecurityScope();
  const query = useInfiniteQuery(memberRepositoryAccessAllQuery(scope, account.actorId));
  useEffect(() => {
    if (query.hasNextPage && !query.isFetchingNextPage) void query.fetchNextPage();
  }, [query.hasNextPage, query.isFetchingNextPage]);
  const readers = new Set(account.repositoryReaderIds);
  const visible =
    query.data && !query.hasNextPage
      ? query.data.pages
          .flatMap((page) => page.repositories)
          .filter((row) => readers.has(row.repositoryId))
          .map((row) => ({ id: row.repositoryId, name: row.name }))
      : undefined;
  return { query, visible, hidden: visible ? account.repositoryReaderIds.filter((id) => !visible.some((x) => x.id === id)) : [] };
}

function AccessSection({ account, writable }: { account: BrowserServiceAccount; writable: boolean }) {
  const mode = accessMode(account);
  const { query, visible, hidden } = useReaderRepositories(account);
  const change = useSettingDialog();
  return (
    <Section title="Access" actions={writable && <SectionChange change={change} label="Change access" />}>
      <div className="grid gap-4">
        <p>
          <span className="font-medium">{accessModeLabels[mode]}</span>{' '}
          <span className="text-muted-foreground">{accessModeHints[mode]}</span>
        </p>
        {mode === 'selected' &&
          (query.isError ? (
            <Failure error={query.error} retry={() => void query.refetch()} />
          ) : !visible ? (
            <Loading>Loading repositories…</Loading>
          ) : (
            <>
              <DataTable
                caption={`Repositories where ${account.name} is a Reader`}
                rows={visible}
                rowKey={(row) => row.id}
                empty={hidden.length ? null : 'No repositories yet. Change access to choose some.'}
                columns={[
                  {
                    header: 'Repository',
                    primary: true,
                    cell: (row) => (
                      <Link
                        to="/repositories/$repository"
                        params={{ repository: repositoryParam({ repositoryId: row.id, name: row.name }) }}
                        className={cellLink}
                      >
                        {row.name}
                      </Link>
                    ),
                  },
                ]}
              />
              {hidden.length > 0 && (
                <p className="text-muted-foreground">
                  {hidden.length === 1 ? 'One more repository is' : `${hidden.length} more repositories are`} not shown because you do not
                  administer {hidden.length === 1 ? 'it' : 'them'}.
                </p>
              )}
            </>
          ))}
      </div>
      {change.open && <ChangeAccess account={account} onClose={change.close} />}
    </Section>
  );
}

function GroupsSection({ account }: { account: BrowserServiceAccount }) {
  const scope = useSecurityScope();
  const member = useQuery(memberQuery(scope, account.actorId));
  return (
    <Section title="Groups" className="mt-8">
      {member.isError ? (
        <Failure error={member.error} retry={() => void member.refetch()} />
      ) : !member.data ? (
        <Loading>Loading groups…</Loading>
      ) : member.data.member.groups.length === 0 ? (
        <p className="text-muted-foreground">Not in any group.</p>
      ) : (
        <ul className="divide-y border-y">
          {member.data.member.groups.map((group) => (
            <li key={group.groupId} className="py-2.5">
              <Link to="/settings/groups/$groupId" params={{ groupId: group.groupId }} className={cellLink}>
                {group.name}
              </Link>
            </li>
          ))}
        </ul>
      )}
    </Section>
  );
}

/** The account's API keys with Revoke, and the creation form revealed inline by the header action. */
function KeysSection({
  account,
  writable,
  creating,
  onCreated,
}: {
  account: BrowserServiceAccount;
  writable: boolean;
  creating: boolean;
  onCreated: () => void;
}) {
  const write = useWriteAction();
  const scope = useSecurityScope();
  const pages = useSectionPages(null);
  const connections = useQuery({ ...memberConnectionsQuery(scope, account.actorId, pages.cursor), placeholderData: keepPreviousData });
  const next = connections.data?.nextCursor;
  const [revoking, setRevoking] = useState<BrowserClientConnection>();
  const [limiting, setLimiting] = useState<BrowserClientConnection>();
  const keys = connections.data?.connections.filter((row) => row.kind === 'ApiKey');
  return (
    <Section title="API keys" className="mt-8">
      <div className="grid gap-4">
        {creating && (
          <div role="region" aria-label="Create API key" className="rounded-xl border bg-card p-4 max-sm:p-3">
            <CreateKey account={account} onDone={onCreated} />
          </div>
        )}
        <DataTable
          caption={`API keys of ${account.name}`}
          rows={keys}
          rowKey={(row) => row.clientConnectionId}
          empty="No API keys yet."
          pending={
            connections.isError ? (
              <Failure error={connections.error} retry={() => void connections.refetch()} />
            ) : (
              <Loading>Loading API keys…</Loading>
            )
          }
          columns={[
            { header: 'Label', primary: true, cell: (row) => <span className="font-medium">{connectionName(row)}</span> },
            { header: 'Created', type: 'date', cell: (row) => formatDate(row.createdAt) },
            { header: 'Last used', type: 'date', cell: (row) => (row.lastUsedAt ? formatDate(row.lastUsedAt) : 'Never') },
            { header: 'Expires', type: 'date', cell: (row) => (row.expiresAt ? formatDate(row.expiresAt) : 'Never') },
            { header: 'Networks', wrap: true, cell: (row) => keyNetworksSummary(row) },
            { header: 'Status', cell: (row) => <Badge variant={row.status === 'Active' ? 'success' : undefined}>{row.status}</Badge> },
            {
              header: 'Actions',
              type: 'actions',
              cell: (row) =>
                writable &&
                row.status === 'Active' && (
                  <span className="flex gap-1">
                    <Button
                      variant="ghost"
                      size="sm"
                      aria-label={`Allowed networks of ${connectionName(row)}`}
                      onClick={() => setLimiting(row)}
                    >
                      Networks
                    </Button>
                    <Button variant="ghost" size="sm" aria-label={`Revoke ${connectionName(row)}`} onClick={() => setRevoking(row)}>
                      Revoke
                    </Button>
                  </span>
                ),
            },
          ]}
          footer={<Pager next={next ? () => pages.next(next) : undefined} previous={pages.previous} />}
        />
      </div>
      {revoking && <RevokeKey connection={revoking} onClose={() => setRevoking(undefined)} />}
      {limiting && (
        <KeyNetworksDialog
          apiKey={limiting}
          name={connectionName(limiting)}
          write={write}
          onClose={() => setLimiting(undefined)}
          onSaved={() => refreshServiceAccounts(scope)}
        />
      )}
    </Section>
  );
}

function CreateKey({ account, onDone }: { account: BrowserServiceAccount; onDone: () => void }) {
  const write = useWriteAction();
  const scope = useSecurityScope();
  const policy = useQuery(apiKeyPolicyQuery(scope));
  const agents = useQuery(clientAgentStatusQuery(scope));
  const workspaceNetworks = useWorkspaceNetworks();
  const [created, setCreated] = useState<{ file: KeyFile; name: string } | null>(null);
  const label = useRef<HTMLInputElement>(null);
  useEffect(() => {
    if (policy.data && !created) label.current?.focus();
  }, [policy.data, created]);
  const create = useMutation({
    mutationFn: async (draft: ApiKeyDraft) => {
      const { publicKey, privateKey } = await generateApiKey();
      const key = await scope.run((signal) =>
        responseData(
          browserCreateServiceAccountApiKey({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { actorId: account.actorId },
            body: creationBody(draft, publicKey),
          }),
        ),
      );
      return { file: buildKeyFile(key, privateKey), name: keyFileName(key.label, key.clientId) };
    },
    onSuccess: (result) => {
      scope.assertCurrent();
      setCreated(result);
    },
    onSettled: () => refreshServiceAccounts(scope),
  });
  if (created) return <KeyFileDownload file={created.file} fileName={created.name} onDone={onDone} />;
  if (policy.isError) return <Failure className="my-0" error={policy.error} retry={() => void policy.refetch()} />;
  if (!policy.data) return <Loading>Loading API key policy…</Loading>;
  return (
    <ApiKeyForm
      ref={label}
      policy={serviceKeyPolicy(policy.data)}
      actorId={account.actorId}
      aiAvailable={agents.data?.api ?? false}
      workspaceNetworks={workspaceNetworks}
      submitting={create.isPending}
      write={write}
      onSubmit={(draft) => create.mutate(draft)}
      onCancel={onDone}
    >
      {create.isError && (
        <Failure
          className="my-0"
          error={create.error}
          title={
            create.error instanceof BrowserError && create.error.status === 409
              ? 'This service account has the most active API keys allowed. Revoke one it no longer uses.'
              : 'The key was not created'
          }
        />
      )}
    </ApiKeyForm>
  );
}

function RevokeKey({ connection, onClose }: { connection: BrowserClientConnection; onClose: () => void }) {
  const write = useWriteAction();
  const scope = useSecurityScope();
  const revoke = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserRevokeClientConnection({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { clientConnectionId: connection.clientConnectionId },
          }),
        ),
      ),
    onSuccess: () => {
      refreshServiceAccounts(scope);
      onClose();
    },
  });
  return (
    <ConfirmDialog
      write={write}
      title={`Revoke ${connectionName(connection)}?`}
      description={<p>{revokeConsequence(connection)} Revoking cannot be undone.</p>}
      action="Revoke key"
      pendingAction="Revoking…"
      destructive
      pending={revoke.isPending}
      error={revoke.error ?? undefined}
      errorTitle="The key was not revoked"
      onConfirm={() => revoke.mutate()}
      onClose={onClose}
    />
  );
}

/** One change of the account against its revision; the request carries every field, so the parts not being changed stay as they are. */
function useChangeAccount(account: BrowserServiceAccount, onClose: SettingDialogClose) {
  const scope = useSecurityScope();
  return useMutation({
    mutationFn: (change: Partial<Omit<BrowserServiceAccountChange, 'expectedRevision'>>) =>
      scope.run((signal) =>
        responseData(
          browserChangeServiceAccount({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { actorId: account.actorId },
            body: {
              name: account.name,
              description: account.description,
              state: account.state,
              tenantRoles: account.tenantRoles,
              repositoryReaderIds: account.repositoryReaderIds,
              ...change,
              expectedRevision: account.revision,
            },
          }),
        ),
      ),
    onSuccess: () => {
      refreshServiceAccounts(scope);
      onClose('saved');
    },
  });
}

function EditServiceAccount({ account, onClose }: { account: BrowserServiceAccount; onClose: SettingDialogClose }) {
  const write = useWriteAction();
  const id = useId();
  const [name, setName] = useState(account.name);
  const [description, setDescription] = useState(account.description ?? '');
  const change = useChangeAccount(account, onClose);
  const failure = nameFailure(change.error);
  const trimmed = name.trim(),
    text = description.trim();
  return (
    <SettingDialog
      title="Edit service account"
      description="The name and description show wherever the service account appears."
      action="Save"
      write={write}
      ready={trimmed !== '' && (trimmed !== account.name || text !== (account.description ?? ''))}
      pending={change.isPending}
      error={failure.other}
      errorTitle="The service account was not saved"
      onSubmit={() => change.mutate({ name: trimmed, description: text || null })}
      onClose={onClose}
    >
      <Field id={`${id}-name`} label="Name" error={failure.name}>
        <Input
          id={`${id}-name`}
          value={name}
          onChange={(event) => setName(event.target.value)}
          maxLength={100}
          autoComplete="off"
          aria-invalid={!!failure.name}
        />
      </Field>
      <Field id={`${id}-description`} label="Description (optional)">
        <Textarea
          id={`${id}-description`}
          value={description}
          onChange={(event) => setDescription(event.target.value)}
          maxLength={500}
          rows={3}
        />
      </Field>
    </SettingDialog>
  );
}

/** Replaces the account's access; repositories the caller does not administer keep their Reader role. */
function ChangeAccess({ account, onClose }: { account: BrowserServiceAccount; onClose: SettingDialogClose }) {
  const { visible, hidden, query } = useReaderRepositories(account);
  const [mode, setMode] = useState<AccessMode>(accessMode(account));
  const [chosen, setChosen] = useState<Choice[]>();
  useEffect(() => {
    if (visible && !chosen) setChosen(visible);
  }, [visible, chosen]);
  const write = useWriteAction();
  const change = useChangeAccount(account, onClose);
  return (
    <SettingDialog
      title={`Access of ${account.name}`}
      description="Programs using its API keys get this access."
      action="Save access"
      wide
      write={write}
      ready={chosen !== undefined}
      pending={change.isPending}
      error={change.error ?? query.error ?? undefined}
      errorTitle={change.isError ? 'The access was not saved' : 'The repositories could not be loaded'}
      onSubmit={() =>
        change.mutate({
          tenantRoles: rolesOf(mode),
          repositoryReaderIds: [...hidden, ...(mode === 'selected' ? chosen!.map((x) => x.id) : [])],
        })
      }
      onClose={onClose}
    >
      {chosen ? (
        <AccessFields mode={mode} onMode={setMode} chosen={chosen} onChosen={setChosen} kept={hidden.length} />
      ) : (
        <Loading>Loading repositories…</Loading>
      )}
    </SettingDialog>
  );
}

/** Disabling revokes the account's API keys at once and keeps its access for when it is enabled again. */
function ChangeState({ account, onClose }: { account: BrowserServiceAccount; onClose: SettingDialogClose }) {
  const write = useWriteAction();
  const change = useChangeAccount(account, onClose);
  const disable = account.state === 'Active';
  return (
    <ConfirmDialog
      write={write}
      title={disable ? `Disable ${account.name}?` : `Enable ${account.name}?`}
      description={
        disable ? (
          <p>Its API keys are revoked at once, so programs using them stop working. Its access is kept for when you enable it again.</p>
        ) : (
          <p>It gets its access back. Create a new API key so a program can use it.</p>
        )
      }
      action={disable ? 'Disable' : 'Enable'}
      pendingAction="Saving…"
      destructive={disable}
      pending={change.isPending}
      error={change.error ?? undefined}
      errorTitle={disable ? 'The service account was not disabled' : 'The service account was not enabled'}
      onConfirm={() => change.mutate({ state: disable ? 'Disabled' : 'Active' })}
      onClose={onClose}
    />
  );
}
