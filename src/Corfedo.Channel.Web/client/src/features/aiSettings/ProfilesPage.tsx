import { useMutation, useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { EllipsisIcon, PlusIcon } from 'lucide-react';
import { browserDeleteAiProfile, browserSetAiDefaultProfile, type BrowserAiManagedProfile } from '../../api/generated';
import { responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { useWriteAction } from '../../app/writeAction';
import { Failure, Loading, PageTitle } from '../../components/Primitives';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { DataTable, RowLink } from '../../components/corfedo/DataTable';
import { useDialog } from '../../components/corfedo/dialogs';
import { WriteMenuItem } from '../../components/corfedo/WriteButton';
import { formatCount } from './model';
import { refreshAiSettings, managedProfilesQuery, providersQuery } from './queries';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu';

/** `/settings/ai/profiles`: the profiles members choose from when they ask a question. */
export function ProfilesPage() {
  const scope = useSecurityScope();
  const query = useQuery(managedProfilesQuery(scope));
  const providers = useQuery(providersQuery(scope));
  const deleting = useDialog<BrowserAiManagedProfile>();
  const write = useWriteAction();
  const makeDefault = useMutation({
    mutationFn: (profileId: string | undefined) =>
      scope.run((signal) =>
        responseData(
          browserSetAiDefaultProfile({
            client: scope.client,
            signal,
            headers: scope.headers,
            body: { profileId, expectedRevision: query.data?.settingsRevision ?? '0' },
          }),
        ),
      ),
    onSettled: () => refreshAiSettings(scope),
  });
  const providerName = (id: string) =>
    providers.data?.providers.find((item) => item.providerConnectionId === id)?.name ?? 'Deleted provider';
  const noProvider = providers.data?.providers.length === 0;
  return (
    <>
      <PageTitle
        title="Profiles"
        actions={
          !noProvider && (
            <Button asChild>
              <Link to="/settings/ai/profiles/new">
                <PlusIcon aria-hidden="true" />
                Create profile
              </Link>
            </Button>
          )
        }
      >
        The AI assistants members choose from when they ask a question. Each sets the model, instructions and tools. Changes apply to new
        answers; answers in progress keep their version.
      </PageTitle>
      {noProvider && (
        <p className="mb-4 text-muted-foreground">
          Profiles answer with a provider.{' '}
          <Link to="/settings/ai/providers" className="link">
            Add a provider
          </Link>{' '}
          first.
        </p>
      )}
      {makeDefault.isError && <Failure error={makeDefault.error} title="The default profile was not changed" />}
      <DataTable
        caption="Profiles"
        rows={query.data?.profiles}
        rowKey={(profile) => profile.profileId}
        empty="No profile yet. Create one so members can ask questions."
        pending={query.isError ? <Failure error={query.error} retry={() => void query.refetch()} /> : <Loading>Loading profiles…</Loading>}
        columns={[
          {
            header: 'Profile',
            primary: true,
            wrap: true,
            cell: (profile) => (
              <span className="inline-flex flex-wrap items-center gap-x-2 gap-y-1">
                <RowLink to="/settings/ai/profiles/$profileId" params={{ profileId: profile.profileId }} className="font-medium">
                  {profile.name}
                </RowLink>
                {profile.isDefault && <Badge>Default</Badge>}
              </span>
            ),
          },
          {
            header: 'Provider and model',
            wrap: true,
            cell: (profile) => (
              <span className="grid gap-0.5">
                <span>{providerName(profile.settings.providerConnectionId)}</span>
                <span className="font-mono text-code text-muted-foreground">{profile.settings.model}</span>
              </span>
            ),
          },
          {
            header: 'Available to',
            muted: true,
            cell: (profile) =>
              profile.availability === 'AllMembers'
                ? 'All members'
                : `${formatCount(profile.groups.length)} ${profile.groups.length === 1 ? 'group' : 'groups'}`,
          },
          { header: 'Version', type: 'number', narrow: 'hide', cell: (profile) => profile.version },
          {
            header: 'Actions',
            type: 'actions',
            cell: (profile) => (
              <DropdownMenu>
                <DropdownMenuTrigger asChild>
                  <Button variant="ghost" size="icon" aria-label={`Actions for ${profile.name}`}>
                    <EllipsisIcon />
                  </Button>
                </DropdownMenuTrigger>
                <DropdownMenuContent align="end" onCloseAutoFocus={deleting.menuClosed}>
                  {profile.isDefault ? (
                    <WriteMenuItem action={write} onSelect={() => makeDefault.mutate(undefined)}>
                      Remove as default
                    </WriteMenuItem>
                  ) : (
                    <WriteMenuItem action={write} onSelect={() => makeDefault.mutate(profile.profileId)}>
                      Make default
                    </WriteMenuItem>
                  )}
                  <DropdownMenuSeparator />
                  <DropdownMenuItem variant="destructive" onSelect={() => deleting.choose(profile)}>
                    Delete profile
                  </DropdownMenuItem>
                </DropdownMenuContent>
              </DropdownMenu>
            ),
          },
        ]}
      />
      {deleting.shown && <DeleteProfile profile={deleting.shown} onClose={deleting.close} />}
    </>
  );
}

/**
 * Deletes a profile after a confirmation that names what stops: members' choice of it, the integrations and the CLI, SDK, API key and MCP
 * agents that use it. `onDeleted` follows a deletion (the profile's own page leaves for the list).
 */
export function DeleteProfile({
  profile,
  onClose,
  onDeleted = onClose,
}: {
  profile: BrowserAiManagedProfile;
  onClose: () => void;
  onDeleted?: () => void;
}) {
  const scope = useSecurityScope();
  const write = useWriteAction();
  const remove = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserDeleteAiProfile({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { profileId: profile.profileId },
            body: { expectedRevision: profile.revision },
          }),
        ),
      ),
    onSuccess: () => {
      refreshAiSettings(scope);
      onDeleted();
    },
  });
  return (
    <ConfirmDialog
      title={`Delete ${profile.name}?`}
      destructive
      action="Delete profile"
      pendingAction="Deleting…"
      description={
        <p>
          Members can no longer choose it{profile.isDefault ? ', and the workspace has no default profile' : ''}. Integrations that use it
          stop answering until another profile is chosen. If the CLI, the SDKs, API keys or coding agents use it, Corfedo AI is turned off
          for them. Answers in progress finish, and earlier answers are kept.
        </p>
      }
      pending={remove.isPending}
      write={write}
      error={remove.error ?? undefined}
      errorTitle="The profile was not deleted"
      onConfirm={() => remove.mutate()}
      onClose={onClose}
    />
  );
}
