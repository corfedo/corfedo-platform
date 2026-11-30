import { useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { PlusIcon } from 'lucide-react';
import type { BrowserForgeConnection } from '../../api/generated';
import { useSecurityScope } from '../../app/context';
import { offered, useWriteAction } from '../../app/writeAction';
import { useHandoff } from '../../app/handoff';
import { Failure, Loading, PageTitle } from '../../components/Primitives';
import { DataTable, RowLink } from '../../components/corfedo/DataTable';
import { host, kindInfo, providerLabels } from './kinds';
import { count, date } from './model';
import { HealthBadges, KindIcon } from './parts';
import { connectionsQuery } from './queries';
import { Button } from '@/components/ui/button';

/** Forge connections of the workspace with their state, repository count and last discovery. */
export function SourcesPage() {
  const scope = useSecurityScope();
  const query = useQuery(connectionsQuery(scope));
  const writable = offered(useWriteAction('SourcesWrite'));
  const deleted = useHandoff('sourceDeleted');
  const add = writable && (
    <Button asChild>
      <Link to="/settings/sources/new">
        <PlusIcon aria-hidden="true" />
        Add connection
      </Link>
    </Button>
  );
  return (
    <>
      <PageTitle title="Sources" actions={query.data?.length ? add : undefined}>
        The code hosts, such as GitHub or GitLab, that Corfedo adds repositories from.
      </PageTitle>
      {deleted && (
        <p role="status" className="mb-4 text-muted-foreground">
          {deleted}
        </p>
      )}
      {query.isPending ? (
        <Loading>Loading connections…</Loading>
      ) : query.isError ? (
        <Failure error={query.error} retry={() => void query.refetch()} />
      ) : query.data.length === 0 ? (
        <div className="grid justify-items-start gap-3">
          <p className="text-muted-foreground">Connect a code host to discover and index its repositories.</p>
          {add}
        </div>
      ) : (
        <ConnectionTable connections={query.data} />
      )}
    </>
  );
}

function ConnectionTable({ connections }: { connections: BrowserForgeConnection[] }) {
  return (
    <DataTable
      caption="Connections"
      rows={connections}
      rowKey={(connection) => connection.forgeConnectionId}
      empty={null}
      columns={[
        {
          header: 'Connection',
          primary: true,
          cell: (connection) => (
            <>
              <RowLink to="/settings/sources/$connectionId" params={{ connectionId: connection.forgeConnectionId }} className="font-medium">
                {connection.name}
              </RowLink>
              <span className="block font-mono text-xs text-muted-foreground">{host(connection.forgeOrigin)}</span>
            </>
          ),
        },
        {
          header: 'Credential',
          cell: (connection) => (
            <span className="inline-flex items-center gap-1.5">
              <KindIcon kind={connection.credentialKind} className="size-4 text-muted-foreground" />
              {kindInfo(connection.credentialKind).label}
              {connection.credentialKind === 'GiteaToken' && ` · ${providerLabels[connection.provider]}`}
            </span>
          ),
        },
        { header: 'State', cell: (connection) => <HealthBadges connection={connection} /> },
        { header: 'Repositories', type: 'number', cell: (connection) => count(connection.repositoryCount) },
        { header: 'Last discovery', type: 'date', cell: (connection) => date(connection.lastDiscoveryAt) ?? 'Never' },
      ]}
    />
  );
}
