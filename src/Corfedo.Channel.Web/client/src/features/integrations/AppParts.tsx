import { useMutation, useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { EllipsisIcon } from 'lucide-react';
import type { BrowserIntegrationSummary } from '../../api/generated';
import { useSecurityScope } from '../../app/context';
import { useWriteAction, type WriteAction } from '../../app/writeAction';
import { Failure, Loading, Section } from '../../components/Primitives';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { DataTable, RowLink } from '../../components/corfedo/DataTable';
import type { useDialog } from '../../components/corfedo/dialogs';
import { WriteMenuItem } from '../../components/corfedo/WriteButton';
import { installationState } from './integrations';
import { StateBadge } from './parts';
import type { IntegrationProviderUi, ProviderApp } from './providers';
import { integrationsQuery, refreshIntegrations } from './queries';
import { Button } from '@/components/ui/button';
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuTrigger } from '@/components/ui/dropdown-menu';

/** Where an app is used: the integrations that use it now, and whether any integration, a removed one too, ever used it. */
export type AppUse = { integrations?: BrowserIntegrationSummary[]; everUsed?: boolean; error?: Error | null; retry: () => void };

export function useAppUse(appId: string): AppUse {
  const scope = useSecurityScope();
  const current = useQuery(integrationsQuery(scope));
  const removed = useQuery(integrationsQuery(scope, true));
  const integrations = current.data?.installations.filter((x) => x.app.appId === appId);
  return {
    integrations,
    everUsed:
      integrations && removed.data ? integrations.length > 0 || removed.data.installations.some((x) => x.app.appId === appId) : undefined,
    error: current.error ?? removed.error,
    retry: () => {
      void current.refetch();
      void removed.refetch();
    },
  };
}

/**
 * An app page's actions: adding the app is the primary action while it is ready and used nowhere, except on a page that shows the app's
 * setup steps (`steps`), whose last step adds it; an own app's `⋯` menu enables or disables it, and removes it while no integration uses or
 * used it.
 */
export function AppActions({
  app,
  ui,
  use,
  write,
  dialog,
  onEnable,
  steps,
}: {
  app: ProviderApp;
  ui: IntegrationProviderUi;
  use: AppUse;
  write: WriteAction;
  dialog: ReturnType<typeof useDialog<'disable' | 'remove'>>;
  onEnable: () => void;
  steps: boolean;
}) {
  const unused = use.integrations?.length === 0;
  const removable = use.everUsed === false;
  return (
    <>
      {app.status === 'Ready' && unused && !steps && (
        <Button asChild>
          <Link to={ui.routes.add} params={{ appId: app.appId }}>
            {ui.addTo}
          </Link>
        </Button>
      )}
      {app.kind === 'Tenant' && (app.status !== 'Draft' || removable) && (
        <DropdownMenu>
          <DropdownMenuTrigger asChild>
            <Button variant="ghost" size="icon" aria-label={`More actions for ${app.name}`}>
              <EllipsisIcon />
            </Button>
          </DropdownMenuTrigger>
          <DropdownMenuContent align="end" onCloseAutoFocus={dialog.menuClosed}>
            {app.status === 'Disabled' ? (
              <WriteMenuItem action={write} onSelect={onEnable}>
                Enable
              </WriteMenuItem>
            ) : (
              app.status === 'Ready' && (
                <DropdownMenuItem variant="destructive" onSelect={() => dialog.choose('disable')}>
                  Disable
                </DropdownMenuItem>
              )
            )}
            {removable && (
              <DropdownMenuItem variant="destructive" onSelect={() => dialog.choose('remove')}>
                Remove app
              </DropdownMenuItem>
            )}
          </DropdownMenuContent>
        </DropdownMenu>
      )}
    </>
  );
}

/**
 * The integrations that use the app. Once it is used, adding it to another of the provider's workspaces is the section's action while the
 * provider lets the app be added again (`canAdd`); otherwise a sentence under the table says that it cannot and links to setting up another app.
 */
export function UsedIn({ app, ui, use, writable }: { app: ProviderApp; ui: IntegrationProviderUi; use: AppUse; writable: boolean }) {
  const used = (use.integrations?.length ?? 0) > 0;
  const addable = ui.canAdd(app, used);
  const add = writable && used && addable && app.status === 'Ready' && (
    <Button asChild variant="outline">
      <Link to={ui.routes.add} params={{ appId: app.appId }}>
        {ui.addToAnother}
      </Link>
    </Button>
  );
  return (
    <Section title="Used in" actions={add}>
      {use.error ? (
        <Failure error={use.error} retry={use.retry} />
      ) : !use.integrations ? (
        <Loading>Loading integrations…</Loading>
      ) : !used ? (
        <p className="text-muted-foreground">{ui.notAdded}</p>
      ) : (
        <>
          <DataTable
            caption="Used in"
            rows={use.integrations}
            rowKey={(row) => row.installationId}
            empty={null}
            columns={[
              {
                header: ui.workspace,
                primary: true,
                wrap: true,
                cell: (row) => (
                  <RowLink
                    to="/settings/integrations/$integrationId"
                    params={{ integrationId: row.installationId }}
                    className="font-medium"
                  >
                    {row.externalWorkspaceName}
                  </RowLink>
                ),
              },
              { header: 'State', cell: (row) => <StateBadge state={installationState(row)} /> },
            ]}
          />
          {!addable && ui.addedOnce && (
            <p className="mt-3 text-muted-foreground">
              {ui.addedOnce} To connect another,{' '}
              {writable ? (
                <Link to={ui.routes.newApp} className="link">
                  set up another app
                </Link>
              ) : (
                'set up another app'
              )}
              .
            </p>
          )}
        </>
      )}
    </Section>
  );
}

/** Removes an own app no integration uses or used, after its confirmation; `onRemoved` leaves a page the app no longer has. */
export function RemoveAppDialog({
  app,
  ui,
  onClose,
  onRemoved,
}: {
  app: Pick<ProviderApp, 'appId' | 'name' | 'revision'>;
  ui: IntegrationProviderUi;
  onClose: () => void;
  onRemoved?: () => void;
}) {
  const write = useWriteAction('IntegrationsWrite');
  const scope = useSecurityScope();
  const remove = useMutation({
    mutationFn: () => ui.removeApp(scope, app),
    onSuccess: () => {
      refreshIntegrations(scope);
      if (onRemoved) onRemoved();
      else onClose();
    },
  });
  return (
    <ConfirmDialog
      write={write}
      title={`Remove ${app.name}?`}
      destructive
      action="Remove app"
      pendingAction="Removing…"
      description={<p>{ui.appRemoved}</p>}
      pending={remove.isPending}
      error={remove.error ?? undefined}
      errorTitle="The app was not removed"
      onConfirm={() => remove.mutate()}
      onClose={onClose}
    />
  );
}
