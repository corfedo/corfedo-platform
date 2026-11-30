import { useId, useState } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { PlusIcon } from 'lucide-react';
import {
  browserSetAllowedSignInConnections,
  type BrowserSignInConnections,
  type BrowserSignInConnectionSummary,
} from '../../api/generated';
import { responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { offered, useWriteAction } from '../../app/writeAction';
import { Failure, Loading, PageTitle, Section } from '../../components/Primitives';
import { DataTable, RowLink } from '../../components/corfedo/DataTable';
import { DialogSetting, SettingDialog, SettingRows, type SettingDialogClose } from '../../components/corfedo/SettingRows';
import { templates } from '../setup/templates';
import { SignInIcon } from './NewConnectionPage';
import { refreshSignIn, stateLabels, stateVariant, signInConnectionsQuery } from './queries';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Checkbox } from '@/components/ui/checkbox';

/** The workspace's sign-in connections, which of them members may use, and what to do when no administrator can sign in. */
export function SignInPage() {
  const scope = useSecurityScope();
  const query = useQuery(signInConnectionsQuery(scope));
  const writable = offered(useWriteAction('SignInWrite'));
  const add = writable && (
    <Button asChild>
      <Link to="/settings/sign-in/new">
        <PlusIcon aria-hidden="true" />
        Add connection
      </Link>
    </Button>
  );
  return (
    <>
      <PageTitle title="Sign-in" actions={query.data?.connections.length ? add : undefined}>
        The identity providers members sign in with. A connection admits people whose sign-in satisfies its conditions.
      </PageTitle>
      {query.isPending ? (
        <Loading>Loading connections…</Loading>
      ) : query.isError ? (
        <Failure error={query.error} retry={() => void query.refetch()} />
      ) : (
        <>
          {query.data.connections.length === 0 ? (
            <div className="mb-8 grid justify-items-start gap-3">
              <p className="text-muted-foreground">This workspace has no sign-in connection.</p>
              {add}
            </div>
          ) : (
            <ConnectionTable connections={query.data.connections} />
          )}
          {query.data.connections.length > 0 && <AllowedSetting data={query.data} writable={writable} />}
        </>
      )}
      <Section title="If no administrator can sign in" className="mt-8">
        <RecoveryText />
      </Section>
    </>
  );
}

/** How a deployment operator recovers sign-in when no administrator can sign in. */
export function RecoveryText() {
  return (
    <p className="max-w-[75ch] text-muted-foreground">
      Changes that would leave no active administrator able to sign in are refused. If sign-in breaks at the provider, a deployment operator
      runs <code className="font-mono text-code text-foreground">recovery issue --workspace</code> with this workspace’s address name. It
      prints a single-use recovery link, valid for 30 minutes, that repairs sign-in connections and can appoint an administrator.
    </p>
  );
}

function ConnectionTable({ connections }: { connections: BrowserSignInConnectionSummary[] }) {
  return (
    <DataTable
      caption="Sign-in connections"
      rows={connections}
      rowKey={(connection) => connection.connectionId}
      empty={null}
      columns={[
        {
          header: 'Connection',
          primary: true,
          wrap: true,
          cell: (connection) => (
            <>
              <RowLink to="/settings/sign-in/$connectionId" params={{ connectionId: connection.connectionId }} className="font-medium">
                {connection.name}
              </RowLink>
              <span className="block break-all font-mono text-xs text-muted-foreground">{connection.issuer}</span>
            </>
          ),
        },
        {
          header: 'Provider',
          cell: (connection) => (
            <span className="inline-flex items-center gap-2">
              <SignInIcon template={connection.template} className="size-4" />
              {templates[connection.template].label}
            </span>
          ),
        },
        {
          header: 'State',
          cell: (connection) => (
            <span className="inline-flex flex-wrap gap-1.5">
              <Badge variant={stateVariant(connection.state)}>{stateLabels[connection.state]}</Badge>
              {connection.hasCandidate && connection.state !== 'Draft' && <Badge variant="warning">Unactivated changes</Badge>}
              {connection.managed && <Badge variant="outline">Managed by deployment</Badge>}
            </span>
          ),
        },
        {
          header: 'Members',
          cell: (connection) =>
            connection.preferred ? (
              'Allowed · offered first'
            ) : connection.allowed ? (
              'Allowed'
            ) : (
              <span className="text-muted-foreground">Not allowed</span>
            ),
        },
      ]}
    />
  );
}

/** The allowed connections and the preferred one as one setting row; Change edits both together. */
function AllowedSetting({ data, writable }: { data: BrowserSignInConnections; writable: boolean }) {
  const allowed = data.connections.filter((connection) => connection.allowed);
  const preferred = allowed.find((connection) => connection.preferred);
  return (
    <div className="mt-8">
      <SettingRows>
        <DialogSetting
          name="Members sign in with"
          label="Change how members sign in"
          writable={writable}
          value={
            <>
              <span className="block text-foreground">
                {allowed.length === 0 ? 'No connection. Nobody can sign in.' : allowed.map((connection) => connection.name).join(', ')}
              </span>
              {preferred ? `${preferred.name} is offered first on the sign-in page.` : 'No connection is offered first.'}
            </>
          }
          dialog={(close) => <AllowedDialog data={data} onClose={close} />}
        />
      </SettingRows>
    </div>
  );
}

function AllowedDialog({ data, onClose }: { data: BrowserSignInConnections; onClose: SettingDialogClose }) {
  const write = useWriteAction('SignInWrite');
  const scope = useSecurityScope();
  const id = useId();
  const [allowed, setAllowed] = useState(() => data.connections.filter((x) => x.allowed).map((x) => x.connectionId));
  const [preferred, setPreferred] = useState(() => data.connections.find((x) => x.preferred)?.connectionId ?? '');
  const removed = data.connections.filter((x) => x.allowed && !allowed.includes(x.connectionId));
  const save = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserSetAllowedSignInConnections({
            client: scope.client,
            signal,
            headers: scope.headers,
            body: {
              allowed,
              preferred: preferred && allowed.includes(preferred) ? preferred : null,
              expectedAccessRevision: data.accessRevision,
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
      title="Members sign in with"
      action="Save"
      write={write}
      pending={save.isPending}
      error={save.error}
      errorTitle="Sign-in was not changed"
      description="Choose the connections members may use and the one offered first. Only an enabled connection can be offered first."
      onSubmit={() => save.mutate()}
      onClose={onClose}
    >
      <fieldset className="grid gap-2">
        <legend className="sr-only">Allowed connections</legend>
        {data.connections.map((connection) => {
          const checked = allowed.includes(connection.connectionId);
          return (
            <div key={connection.connectionId} className="flex flex-wrap items-center justify-between gap-x-4 gap-y-1 rounded-md px-1 py-1">
              <label className="flex min-w-0 items-center gap-2">
                <Checkbox
                  checked={checked}
                  onCheckedChange={(value) => {
                    setAllowed((current) =>
                      value === true ? [...current, connection.connectionId] : current.filter((x) => x !== connection.connectionId),
                    );
                    if (value !== true && preferred === connection.connectionId) setPreferred('');
                  }}
                />
                <span className="min-w-0">
                  {connection.name}
                  {connection.state !== 'Enabled' && <span className="text-muted-foreground"> · {stateLabels[connection.state]}</span>}
                </span>
              </label>
              <label className="flex items-center gap-2 text-muted-foreground">
                <input
                  type="radio"
                  name={`${id}-preferred`}
                  className="accent-primary"
                  checked={preferred === connection.connectionId}
                  disabled={!checked || connection.state !== 'Enabled'}
                  onChange={() => setPreferred(connection.connectionId)}
                />
                Offered first
              </label>
            </div>
          );
        })}
      </fieldset>
      {removed.length > 0 && (
        <p role="status" className="rounded-lg bg-warning-container px-4 py-3 text-foreground">
          People who can sign in only through {removed.map((x) => x.name).join(', ')} will no longer be able to sign in to this workspace.
        </p>
      )}
    </SettingDialog>
  );
}
