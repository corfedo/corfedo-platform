import { useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { EllipsisIcon, PlusIcon } from 'lucide-react';
import type { BrowserIntegrationProvider, BrowserIntegrationSummary } from '../../api/generated';
import { useSecurityScope } from '../../app/context';
import { offered, useWriteAction } from '../../app/writeAction';
import { Failure, Loading, PageTitle, Section } from '../../components/Primitives';
import { DataTable, RowLink } from '../../components/corfedo/DataTable';
import { useDialog } from '../../components/corfedo/dialogs';
import { formatDate } from '../../lib/time';
import { RemoveAppDialog } from './AppParts';
import {
  appNextStep,
  appStatusLabels,
  bindingStatusLabels,
  installationState,
  readyToAddLabel,
  requestNextStep,
  unconnectedApps,
  type Label,
} from './integrations';
import { IntegrationOptionTiles, ProviderIcon, StateBadge } from './parts';
import { providerOrder, providers } from './providers';
import { integrationsQuery, teamsBindingsQuery, useProviderApps } from './queries';
import { Button } from '@/components/ui/button';
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuTrigger } from '@/components/ui/dropdown-menu';

const description = 'Connect the tools your team asks Corfedo from.';

/**
 * An own app that no integration uses and no listed approval request is for, or an approval request that is waiting or approved; `next` names
 * the row's next step, and `approved` says a request's next step is to finish adding.
 */
type Unconnected = { key: string; provider: BrowserIntegrationProvider; name: string; state: Label; next: string } & (
  { kind: 'app'; appId: string; revision: string } | { kind: 'request'; requestId: string; approved: boolean }
);
type UnconnectedApp = Extract<Unconnected, { kind: 'app' }>;

/**
 * `/settings/integrations`: the integrations, then what is not connected yet (the caller's
 * approval requests and the own apps no integration uses, without the apps those requests are for, each row with its next step, and an
 * app's `⋯` menu removing it while no removed integration used it either) and the removed integrations, each while there are any. With
 * nothing to list, the integrations to set up are the page.
 */
export function IntegrationsPage() {
  const scope = useSecurityScope();
  const writable = offered(useWriteAction('IntegrationsWrite'));
  const query = useQuery(integrationsQuery(scope));
  const removed = useQuery(integrationsQuery(scope, true));
  const apps = useProviderApps();
  const bindings = useQuery({ ...teamsBindingsQuery(scope), enabled: writable });
  const installed = query.data?.installations ?? [];
  const requests = bindings.data?.bindings ?? [];
  const unconnected: Unconnected[] = [
    ...providerOrder.flatMap((provider) =>
      unconnectedApps(apps[provider].data ?? [], installed, requests).map((app) => ({
        key: app.appId,
        kind: 'app' as const,
        provider,
        name: app.name,
        appId: app.appId,
        revision: app.revision,
        state: app.status === 'Ready' ? readyToAddLabel : appStatusLabels[app.status],
        next: appNextStep(app.status),
      })),
    ),
    ...requests.map((binding) => ({
      key: binding.pendingBindingId,
      kind: 'request' as const,
      provider: 'Teams' as const,
      name: binding.tenantName,
      requestId: binding.pendingBindingId,
      approved: binding.status === 'Granted',
      state: bindingStatusLabels[binding.status],
      next: requestNextStep(binding.status),
    })),
  ];
  const removing = useDialog<UnconnectedApp>();
  const removable = (row: Unconnected): row is UnconnectedApp =>
    row.kind === 'app' && !!removed.data && !removed.data.installations.some((x) => x.app.appId === row.appId);
  // The next steps stay in one column: a row without a menu keeps the menu's place while another row has one.
  const menus = writable && unconnected.some(removable);
  const appsLoaded = providerOrder.every((provider) => !apps[provider].isPending);
  const empty = installed.length === 0 && unconnected.length === 0 && (removed.data?.installations.length ?? 0) === 0;
  const add = writable && (
    <Button asChild>
      <Link to="/settings/integrations/new">
        <PlusIcon aria-hidden="true" />
        Add integration
      </Link>
    </Button>
  );
  return (
    <>
      <PageTitle title="Integrations" actions={!empty && add}>
        {description}
      </PageTitle>
      {query.isPending || !appsLoaded ? (
        <Loading>Loading integrations…</Loading>
      ) : query.isError ? (
        <Failure error={query.error} retry={() => void query.refetch()} />
      ) : // With nothing to list, the integrations to set up are the page.
      empty ? (
        writable ? (
          <div className="grid gap-3">
            <p className="text-muted-foreground">No integration yet. Choose one to set it up.</p>
            <IntegrationOptionTiles />
          </div>
        ) : (
          <p className="text-muted-foreground">No integration yet.</p>
        )
      ) : (
        <>
          {installed.length > 0 && (
            <div className="mb-8">
              <DataTable
                caption="Integrations"
                rows={installed}
                rowKey={(row) => row.installationId}
                empty={null}
                columns={[
                  { header: 'Integration', primary: true, wrap: true, cell: (row) => <IntegrationName row={row} rows={installed} /> },
                  { header: 'State', cell: (row) => <StateBadge state={installationState(row)} /> },
                  { header: 'Added', type: 'date', cell: (row) => formatDate(row.installedAt) },
                ]}
              />
            </div>
          )}
          {unconnected.length > 0 && (
            <Section title="Not connected yet">
              <DataTable
                caption="Not connected yet"
                rows={unconnected}
                rowKey={(row) => row.key}
                empty={null}
                columns={[
                  {
                    header: 'Name',
                    primary: true,
                    wrap: true,
                    cell: (row) => (
                      <span className="flex items-center gap-3">
                        <ProviderIcon provider={row.provider} className="size-6" />
                        {row.kind === 'app' ? (
                          <RowLink to={providers[row.provider].routes.app} params={{ appId: row.appId }} className="grid">
                            <span className="font-medium">{providers[row.provider].name}</span>{' '}
                            <span className="text-muted-foreground">{row.name}</span>
                          </RowLink>
                        ) : (
                          <RowLink
                            to="/settings/integrations/teams/requests/$requestId"
                            params={{ requestId: row.requestId }}
                            className="grid"
                          >
                            <span className="font-medium">{providers[row.provider].name}</span>{' '}
                            <span className="text-muted-foreground">{row.name}</span>
                          </RowLink>
                        )}
                      </span>
                    ),
                  },
                  { header: 'State', cell: (row) => <StateBadge state={row.state} /> },
                  {
                    header: 'Actions',
                    type: 'actions',
                    cell: (row) => (
                      <span className="inline-flex items-center gap-1">
                        <Button asChild variant="outline" size="sm">
                          {row.kind === 'app' ? (
                            <Link
                              to={providers[row.provider].routes.app}
                              params={{ appId: row.appId }}
                              aria-label={`${row.next}: ${row.name}`}
                            >
                              {row.next}
                            </Link>
                          ) : (
                            // Finish adding hands the request to its page, which completes one for the workspace's own app. The row's name only opens the page.
                            <Link
                              to="/settings/integrations/teams/requests/$requestId"
                              params={{ requestId: row.requestId }}
                              state={row.approved ? { finishAdding: row.requestId } : undefined}
                              aria-label={`${row.next}: ${row.name}`}
                            >
                              {row.next}
                            </Link>
                          )}
                        </Button>
                        {writable && removable(row) ? (
                          <DropdownMenu>
                            <DropdownMenuTrigger asChild>
                              <Button variant="ghost" size="icon-sm" aria-label={`More actions for ${row.name}`}>
                                <EllipsisIcon />
                              </Button>
                            </DropdownMenuTrigger>
                            <DropdownMenuContent align="end" onCloseAutoFocus={removing.menuClosed}>
                              <DropdownMenuItem variant="destructive" onSelect={() => removing.choose(row)}>
                                Remove app
                              </DropdownMenuItem>
                            </DropdownMenuContent>
                          </DropdownMenu>
                        ) : (
                          menus && <span className="size-7 pointer-coarse:size-10" aria-hidden="true" />
                        )}
                      </span>
                    ),
                  },
                ]}
              />
            </Section>
          )}
          {(removed.data?.installations.length ?? 0) > 0 && (
            <Section title="Removed">
              <DataTable
                caption="Removed integrations"
                rows={removed.data?.installations}
                rowKey={(row) => row.installationId}
                empty={null}
                columns={[
                  {
                    header: 'Integration',
                    primary: true,
                    wrap: true,
                    cell: (row) => <IntegrationName row={row} rows={removed.data?.installations ?? []} />,
                  },
                  { header: 'Added', type: 'date', cell: (row) => formatDate(row.installedAt) },
                  { header: 'Removed', type: 'date', cell: (row) => row.uninstalledAt && formatDate(row.uninstalledAt) },
                ]}
              />
            </Section>
          )}
        </>
      )}
      {removing.shown && <RemoveAppDialog app={removing.shown} ui={providers[removing.shown.provider]} onClose={removing.close} />}
    </>
  );
}

/** The provider above the integration's name; integrations that share one provider workspace also name their app. */
function IntegrationName({ row, rows }: { row: BrowserIntegrationSummary; rows: readonly BrowserIntegrationSummary[] }) {
  const shared = rows.some(
    (x) => x.installationId !== row.installationId && x.provider === row.provider && x.externalWorkspaceId === row.externalWorkspaceId,
  );
  return (
    <span className="flex items-center gap-3">
      <ProviderIcon provider={row.provider} className="size-6" />
      <RowLink to="/settings/integrations/$integrationId" params={{ integrationId: row.installationId }} className="grid">
        <span className="font-medium">{providers[row.provider].name}</span>{' '}
        <span className="text-muted-foreground">
          {row.externalWorkspaceName}
          {shared && ` · ${row.app.name}`}
        </span>
      </RowLink>
    </span>
  );
}

/** `/settings/integrations/new`: choose the integration to set up; each tile continues its setup where it stands. */
export function IntegrationPickerPage() {
  const trail = (
    <Link to="/settings/integrations" className="hover:underline">
      Integrations
    </Link>
  );
  return (
    <>
      <PageTitle title="Add integration" trail={trail}>
        {description}
      </PageTitle>
      <IntegrationOptionTiles />
    </>
  );
}
