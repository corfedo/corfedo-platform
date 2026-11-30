import { useEffect, useRef, useState, type ReactNode } from 'react';
import { Link } from '@tanstack/react-router';
import { keepPreviousData, useMutation, useQuery } from '@tanstack/react-query';
import { CheckCircle2Icon, EllipsisIcon, Loader2Icon } from 'lucide-react';
import {
  browserReplaceApiKeyPublicKeys,
  browserRevokeClientConnection,
  type BrowserClientConnection,
  type BrowserClientConnectionKind,
} from '../../api/generated';
import { responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { Failure, Loading, PageTitle, Section, Status } from '../../components/Primitives';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { DataTable } from '../../components/corfedo/DataTable';
import { Pager, useSectionPages } from '../../components/corfedo/Pager';
import { permissionLabels } from './ApiKeyForm';
import { KeyNetworksDialog, keyNetworksSummary } from './KeyNetworks';
import { CreateApiKeyAction, CreateApiKeyPanel, useKeyCreation } from './CreateApiKey';
import { KeyFileDownload } from './KeyFileDownload';
import { buildKeyFile, generateApiKey, keyFileName, type KeyFile } from './keyFile';
import { connectionName, revokeConsequence } from './connections';
import { connectKeys, ownConnectionsQuery } from './queries';
import { installation } from './installation';
import { LinkedAccounts } from '../integrations/LinkedAccounts';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuTrigger } from '@/components/ui/dropdown-menu';
import { RadioGroup, RadioGroupItem } from '@/components/ui/radio-group';
import { formatDate } from '../../lib/time';

const date = (value?: string | null) => (value ? formatDate(value) : undefined);
const keyName = (key: BrowserClientConnection) => key.label || key.clientId;
const permissions = (connection: BrowserClientConnection) => permissionLabels(connection.capabilities).join(', ');
const repositories = (connection: BrowserClientConnection) =>
  connection.repositorySelection.mode === 'All' ? 'All repositories' : `${connection.repositorySelection.count} repositories`;

/** What the page is doing to one connection: rotating a key inline, finishing an earlier rotation, or confirming a revocation. */
type Task = { kind: 'rotate' | 'finish' | 'revoke' | 'networks'; connection: BrowserClientConnection };

/**
 * The caller's own connections in this workspace in two groups: signed-in clients, which can be revoked, and API keys, which can
 * also be created and rotated. Each group pages on its own.
 */
export function ConnectionsPage() {
  const scope = useSecurityScope();
  const creation = useKeyCreation();
  const [task, setTask] = useState<Task | null>(null);
  const opener = useRef<HTMLElement | null>(null);
  // Tasks start from a row's menu; focus returns to the menu's trigger, which names its menu by `aria-labelledby`.
  const start = (next: Task) => {
    const active = document.activeElement as HTMLElement | null;
    const menu = active?.closest('[role=menu]');
    opener.current = (menu && document.getElementById(menu.getAttribute('aria-labelledby') ?? '')) || active;
    setTask(next);
  };
  // A revoked row has no menu any more; focus then moves to the page heading.
  const finish = () => {
    setTask(null);
    requestAnimationFrame(() => {
      if (opener.current?.isConnected) opener.current.focus();
      else document.querySelector<HTMLElement>('#main h1')?.focus();
    });
  };
  const refresh = () => {
    if (!scope.signal.aborted) void scope.queries.invalidateQueries({ queryKey: connectKeys.connections(scope) });
  };
  return (
    <div className="mx-auto w-full max-w-5xl px-6 pt-11 pb-6 max-sm:px-4 max-sm:pt-6">
      <PageTitle title="Connections" actions={<CreateApiKeyAction creation={creation} />}>
        Clients you signed in, API keys you created and chat accounts you linked in this workspace.
      </PageTitle>
      <div className="grid gap-6">
        <CreateApiKeyPanel creation={creation} manageLink={false} />
        {task?.kind === 'rotate' && (
          <RotateKey
            key={task.connection.clientConnectionId}
            apiKey={task.connection}
            onDone={() => {
              refresh();
              finish();
            }}
          />
        )}
        <Section title="Signed-in clients" className="mb-0">
          <ConnectionGroup
            kind="Interactive"
            noun="signed-in clients"
            empty={
              <>
                No client is signed in to this workspace.{' '}
                <Link to="/connect" className="font-medium link">
                  Connect a coding agent
                </Link>
              </>
            }
          >
            {(rows) => <ClientTable clients={rows} onTask={start} />}
          </ConnectionGroup>
        </Section>
        <Section title="API keys" className="mb-0">
          <ConnectionGroup
            kind="ApiKey"
            noun="API keys"
            empty="You have no API keys in this workspace. Create one for an SDK, the HTTP API or CI."
          >
            {(rows) => <KeyTable keys={rows} onTask={start} />}
          </ConnectionGroup>
        </Section>
        <LinkedAccounts />
      </div>
      {task?.kind === 'revoke' && <RevokeConnection connection={task.connection} onClose={finish} onRevoked={refresh} />}
      {task?.kind === 'finish' && <FinishRotation apiKey={task.connection} onClose={finish} onFinished={refresh} />}
      {task?.kind === 'networks' && (
        <KeyNetworksDialog apiKey={task.connection} name={keyName(task.connection)} onClose={finish} onSaved={refresh} />
      )}
    </div>
  );
}

/** The caller's connections of one kind, a page at a time. */
function ConnectionGroup({
  kind,
  noun,
  empty,
  children,
}: {
  kind: BrowserClientConnectionKind;
  noun: string;
  empty: ReactNode;
  children: (rows: BrowserClientConnection[]) => ReactNode;
}) {
  const scope = useSecurityScope();
  const pages = useSectionPages(null);
  const query = useQuery({ ...ownConnectionsQuery(scope, kind, pages.cursor), placeholderData: keepPreviousData });
  const next = query.data?.nextCursor;
  const rows = query.data?.connections ?? [];
  if (query.isPending) return <Loading>Loading {noun}…</Loading>;
  if (query.isError) return <Failure error={query.error} retry={() => void query.refetch()} />;
  if (rows.length === 0) return <p className="text-muted-foreground">{empty}</p>;
  return (
    <div className="grid gap-3">
      {children(rows)}
      <Pager next={next ? () => pages.next(next) : undefined} previous={pages.previous} />
    </div>
  );
}

function Access({ connection }: { connection: BrowserClientConnection }) {
  return (
    <span className="block max-w-72">
      {permissions(connection) || 'No capabilities'}
      <span className="block text-xs text-muted-foreground">{repositories(connection)}</span>
    </span>
  );
}

function ClientTable({ clients, onTask }: { clients: BrowserClientConnection[]; onTask: (task: Task) => void }) {
  return (
    <DataTable
      caption="Signed-in clients"
      rows={clients}
      rowKey={(client) => client.clientConnectionId}
      empty={null}
      columns={[
        {
          header: 'Client',
          primary: true,
          cell: (client) => (
            <>
              <span className="font-medium">{connectionName(client)}</span>
              <span className="block font-mono text-xs text-muted-foreground">{client.clientId}</span>
            </>
          ),
        },
        { header: 'Access', wrap: true, cell: (client) => <Access connection={client} /> },
        { header: 'Status', cell: (client) => <ConnectionStatus connection={client} /> },
        { header: 'Created', type: 'date', cell: (client) => date(client.createdAt) },
        { header: 'Last used', type: 'date', cell: (client) => date(client.lastUsedAt) ?? 'Never' },
        {
          header: 'Actions',
          type: 'actions',
          cell: (client) =>
            client.status === 'Active' && (
              <DropdownMenu>
                <DropdownMenuTrigger asChild>
                  <Button variant="ghost" size="icon-sm" aria-label={`Actions for ${connectionName(client)}`}>
                    <EllipsisIcon />
                  </Button>
                </DropdownMenuTrigger>
                <DropdownMenuContent align="end">
                  <DropdownMenuItem variant="destructive" onSelect={() => onTask({ kind: 'revoke', connection: client })}>
                    Revoke
                  </DropdownMenuItem>
                </DropdownMenuContent>
              </DropdownMenu>
            ),
        },
      ]}
    />
  );
}

function KeyTable({ keys, onTask }: { keys: BrowserClientConnection[]; onTask: (task: Task) => void }) {
  return (
    <DataTable
      caption="API keys"
      rows={keys}
      rowKey={(key) => key.clientConnectionId}
      empty={null}
      columns={[
        {
          header: 'Label',
          primary: true,
          cell: (key) => (
            <>
              <span className="font-medium">{keyName(key)}</span>
              <span className="block font-mono text-xs text-muted-foreground">{key.clientId}</span>
            </>
          ),
        },
        {
          header: 'Access',
          wrap: true,
          cell: (key) => (
            <>
              <Access connection={key} />
              {key.networks && <span className="block max-w-72 text-xs text-muted-foreground">From {keyNetworksSummary(key)}</span>}
            </>
          ),
        },
        { header: 'Keys', type: 'number', cell: (key) => (key.status === 'Active' ? key.keyIds.length : 0) },
        { header: 'Status', cell: (key) => <ConnectionStatus connection={key} /> },
        { header: 'Created', type: 'date', cell: (key) => date(key.createdAt) },
        { header: 'Expires', type: 'date', cell: (key) => date(key.expiresAt) ?? 'Never' },
        { header: 'Last used', type: 'date', cell: (key) => date(key.lastUsedAt) ?? 'Never' },
        { header: 'Actions', type: 'actions', cell: (key) => <KeyActions apiKey={key} onTask={onTask} /> },
      ]}
    />
  );
}

function ConnectionStatus({ connection }: { connection: BrowserClientConnection }) {
  if (connection.status === 'Active')
    return (
      <Badge variant="success">
        <CheckCircle2Icon aria-hidden="true" />
        {connection.keyIds.length > 1 ? 'Rotating' : 'Active'}
      </Badge>
    );
  return <Badge>{connection.status}</Badge>;
}

function KeyActions({ apiKey, onTask }: { apiKey: BrowserClientConnection; onTask: (task: Task) => void }) {
  // The inline rotation panel focuses its heading. It opens once the menu has closed: the open menu keeps focus inside
  // itself, and closing it would otherwise return focus to the trigger.
  const rotating = useRef(false);
  if (apiKey.status !== 'Active') return null;
  return (
    <DropdownMenu>
      <DropdownMenuTrigger asChild>
        <Button variant="ghost" size="icon-sm" aria-label={`Actions for ${keyName(apiKey)}`}>
          <EllipsisIcon />
        </Button>
      </DropdownMenuTrigger>
      <DropdownMenuContent
        align="end"
        onCloseAutoFocus={(event) => {
          if (!rotating.current) return;
          rotating.current = false;
          event.preventDefault();
          onTask({ kind: 'rotate', connection: apiKey });
        }}
      >
        {apiKey.keyIds.length > 1 ? (
          <DropdownMenuItem onSelect={() => onTask({ kind: 'finish', connection: apiKey })}>Finish rotation</DropdownMenuItem>
        ) : (
          <DropdownMenuItem
            onSelect={() => {
              rotating.current = true;
            }}
          >
            Rotate
          </DropdownMenuItem>
        )}
        <DropdownMenuItem onSelect={() => onTask({ kind: 'networks', connection: apiKey })}>Allowed networks</DropdownMenuItem>
        <DropdownMenuItem variant="destructive" onSelect={() => onTask({ kind: 'revoke', connection: apiKey })}>
          Revoke
        </DropdownMenuItem>
      </DropdownMenuContent>
    </DropdownMenu>
  );
}

/**
 * Rotation inline: register a new public key beside the current one, hand over the new key file once, then retire
 * the old key. Until the old key is retired both work, so deployments can switch over.
 */
function RotateKey({ apiKey, onDone }: { apiKey: BrowserClientConnection; onDone: () => void }) {
  const scope = useSecurityScope();
  const heading = useRef<HTMLHeadingElement>(null);
  // The new private key exists only in this state until the download step is done.
  const [created, setCreated] = useState<{ file: KeyFile; name: string } | null>(null);
  const [rotated, setRotated] = useState<{ keyId: string; revision: string } | null>(null);
  useEffect(() => {
    if (!created) heading.current?.focus();
  }, [created, rotated]);
  const register = useMutation({
    mutationFn: async () => {
      const { publicKey, privateKey } = await generateApiKey();
      const result = await scope.run((signal) =>
        responseData(
          browserReplaceApiKeyPublicKeys({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { clientConnectionId: apiKey.clientConnectionId },
            body: { retainKeyIds: apiKey.keyIds, addPublicKeys: [publicKey], expectedRevision: apiKey.revision },
          }),
        ),
      );
      // The key file names the workspace origin, which is also the issuer; the key's resource is the API below it.
      const file = buildKeyFile(
        {
          apiBaseUri: installation.issuer,
          clientId: apiKey.clientId,
          clientConnectionId: apiKey.clientConnectionId,
          tenantId: scope.tenantId!,
          actorId: apiKey.actorId,
        },
        privateKey,
      );
      return { file, name: keyFileName(keyName(apiKey), apiKey.clientId), keyId: privateKey.kid, revision: result.revision };
    },
    onSuccess: (result) => {
      scope.assertCurrent();
      setCreated({ file: result.file, name: result.name });
      setRotated({ keyId: result.keyId, revision: result.revision });
    },
  });
  const retire = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserReplaceApiKeyPublicKeys({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { clientConnectionId: apiKey.clientConnectionId },
            body: { retainKeyIds: [rotated!.keyId], addPublicKeys: [], expectedRevision: rotated!.revision },
          }),
        ),
      ),
    onSuccess: () => {
      scope.assertCurrent();
      onDone();
    },
  });
  return (
    <section aria-labelledby="rotate-title" className="grid gap-3 rounded-xl border bg-card p-4 max-sm:p-3">
      {created ? (
        <KeyFileDownload file={created.file} fileName={created.name} onDone={() => setCreated(null)} />
      ) : rotated ? (
        <>
          <h2 id="rotate-title" tabIndex={-1} ref={heading} className="font-semibold outline-none">
            Retire the old key of {keyName(apiKey)}
          </h2>
          <p className="max-w-[75ch] text-muted-foreground">
            Both key files work until you retire the old one. Replace the old file wherever it is used, then retire it. Later keeps both,
            and you finish from the key's menu.
          </p>
          {retire.isError && <Failure className="my-0" error={retire.error} />}
          <div className="flex flex-wrap gap-2">
            <Button disabled={retire.isPending} onClick={() => retire.mutate()}>
              {retire.isPending && <Loader2Icon className="animate-spin" aria-hidden="true" />}Retire old key
            </Button>
            <Button variant="outline" disabled={retire.isPending} onClick={onDone}>
              Later
            </Button>
          </div>
        </>
      ) : (
        <>
          <h2 id="rotate-title" tabIndex={-1} ref={heading} className="font-semibold outline-none">
            Rotate {keyName(apiKey)}
          </h2>
          <p className="max-w-[75ch] text-muted-foreground">
            A new key pair is generated in this browser and added beside the current key. You download the new key file once, then retire
            the old key when nothing uses it.
          </p>
          {register.isError && <Failure className="my-0" error={register.error} />}
          <div className="flex flex-wrap gap-2">
            <Button disabled={register.isPending} onClick={() => register.mutate()}>
              {register.isPending && <Loader2Icon className="animate-spin" aria-hidden="true" />}
              {register.isPending ? 'Generating key…' : 'Generate new key'}
            </Button>
            <Button variant="outline" disabled={register.isPending} onClick={onDone}>
              Cancel
            </Button>
          </div>
        </>
      )}
    </section>
  );
}

/** A key with two registered public keys keeps the one still in use; the key file's `key.kid` identifies it. */
function FinishRotation({ apiKey, onClose, onFinished }: { apiKey: BrowserClientConnection; onClose: () => void; onFinished: () => void }) {
  const scope = useSecurityScope();
  const [keep, setKeep] = useState<string>();
  const retire = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserReplaceApiKeyPublicKeys({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { clientConnectionId: apiKey.clientConnectionId },
            body: { retainKeyIds: [keep!], addPublicKeys: [], expectedRevision: apiKey.revision },
          }),
        ),
      ),
    onSuccess: () => {
      onFinished();
      onClose();
    },
  });
  return (
    <ConfirmDialog
      title={`Finish rotating ${keyName(apiKey)}`}
      description={
        <p>
          Keep the key in your current key file (its <code className="font-mono text-code">key.kid</code> value). Files with the other key
          stop working.
        </p>
      }
      action="Retire the other key"
      pendingAction="Retiring…"
      destructive
      pending={retire.isPending}
      ready={keep !== undefined}
      error={retire.error ?? undefined}
      errorTitle="The other key was not retired"
      onConfirm={() => retire.mutate()}
      onClose={onClose}
    >
      <RadioGroup value={keep} onValueChange={setKeep} aria-label="Key to keep" className="gap-2">
        {apiKey.keyIds.map((keyId) => (
          <label key={keyId} className="flex min-w-0 cursor-pointer items-center gap-2.5">
            <RadioGroupItem value={keyId} />
            <span className="truncate font-mono text-code">{keyId}</span>
          </label>
        ))}
      </RadioGroup>
    </ConfirmDialog>
  );
}

function RevokeConnection({
  connection,
  onClose,
  onRevoked,
}: {
  connection: BrowserClientConnection;
  onClose: () => void;
  onRevoked: () => void;
}) {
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
      onRevoked();
      onClose();
    },
  });
  const noun = connection.kind === 'ApiKey' ? 'key' : 'client';
  return (
    <ConfirmDialog
      title={`Revoke ${connectionName(connection)}?`}
      description={<p>{revokeConsequence(connection)} Revoking cannot be undone.</p>}
      action={`Revoke ${noun}`}
      pendingAction="Revoking…"
      destructive
      pending={revoke.isPending}
      error={revoke.error ?? undefined}
      errorTitle={`The ${noun} was not revoked`}
      onConfirm={() => revoke.mutate()}
      onClose={onClose}
    />
  );
}
