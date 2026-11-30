import { useEffect, useId, useState } from 'react';
import { keepPreviousData, useMutation, useQuery } from '@tanstack/react-query';
import { useNavigate } from '@tanstack/react-router';
import { PlusIcon, RotateCcwIcon } from 'lucide-react';
import { browserCreateGroup, type BrowserGroupSummary } from '../../api/generated';
import { BrowserError, nameFailure, responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { useHandoff } from '../../app/handoff';
import { offered, useWriteAction } from '../../app/writeAction';
import { PageTitle } from '../../components/Primitives';
import { DataTable, RowLink, cellLine } from '../../components/corfedo/DataTable';
import { FilterBar } from '../../components/corfedo/FilterBar';
import { Pager, useCursorTrail } from '../../components/corfedo/Pager';
import { SettingDialog } from '../../components/corfedo/SettingRows';
import type { GroupSearch } from '../../routes/search';
import { Field } from '../connect/ApiKeyForm';
import { QueryState } from '../security/parts';
import { tenantRoleLabels, tenantRoles } from '../access/roles';
import { claimsOf, sourceDraft, sourceLabel, SourceFields } from './memberSource';
import { refreshGroups, groupsQuery } from './queries';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Textarea } from '@/components/ui/textarea';
import { cn } from '@/lib/utils';

/** The group's workspace permissions in the vocabulary's order, or an empty string. */
const permissionsText = (group: BrowserGroupSummary) =>
  tenantRoles
    .filter((role) => group.tenantRoles.includes(role))
    .map((role) => tenantRoleLabels[role])
    .join(', ');

/**
 * `/settings/groups`: the workspace's groups in name order, with their description, where their members come from, member count, workspace
 * permissions and repository count. The name search and the page cursor are in the URL.
 */
export function GroupsPage({ search }: { search: GroupSearch }) {
  const scope = useSecurityScope();
  const write = useWriteAction('GroupsWrite');
  const navigate = useNavigate({ from: '/settings/groups' });
  const go = (next: GroupSearch, replace = false) => void navigate({ search: (previous) => ({ ...previous, ...next }), replace });
  const query = useQuery({ ...groupsQuery(scope, search), placeholderData: keepPreviousData });
  const pager = useCursorTrail(search.cursor, { ...search, cursor: undefined }, (cursor) => {
    setRestarted(false);
    go({ cursor });
  });
  const deleted = useHandoff('groupDeleted');
  const [creating, setCreating] = useState(false);

  // A cursor the server no longer accepts (an old link) restarts from the first page.
  const [restarted, setRestarted] = useState(false);
  const rejected = query.isError && search.cursor !== undefined && query.error instanceof BrowserError && query.error.status === 400;
  useEffect(() => {
    if (rejected) {
      setRestarted(true);
      go({ cursor: undefined }, true);
    }
  }, [rejected]);

  const groups = query.data?.groups;
  return (
    <>
      <PageTitle
        title="Groups"
        actions={
          offered(write) && (
            <Button onClick={() => setCreating(true)}>
              <PlusIcon aria-hidden="true" />
              Create group
            </Button>
          )
        }
      >
        Groups give their members workspace permissions and repository access. Members are added here, or come from the identity provider
        through sign-in or provisioning.
      </PageTitle>
      {deleted && (
        <p role="status" className="mb-4 text-muted-foreground">
          {deleted}
        </p>
      )}
      {restarted && (
        <p role="status" className="mb-3 flex items-center gap-2 text-muted-foreground">
          <RotateCcwIcon className="size-4 shrink-0" aria-hidden="true" />
          This link pointed to a page that no longer exists. Showing the first page.
        </p>
      )}
      <DataTable
        caption="Groups"
        rows={groups}
        rowKey={(group) => group.groupId}
        empty={search.q ? 'No group matches.' : 'This workspace has no groups.'}
        pending={<QueryState query={query} loading="Loading groups…" />}
        toolbar={
          <FilterBar
            label="Search groups"
            definitions={[]}
            filters={[]}
            onFiltersChange={() => {}}
            text={search.q}
            onText={(q) => {
              setRestarted(false);
              go({ q, cursor: undefined });
            }}
            placeholder="Search groups"
          />
        }
        columns={[
          {
            header: 'Group',
            primary: true,
            cell: (group) => (
              <>
                <span className={cellLine} title={group.name}>
                  <RowLink to="/settings/groups/$groupId" params={{ groupId: group.groupId }} className="font-medium">
                    {group.name}
                  </RowLink>
                </span>
                {group.description && (
                  <span className={cn(cellLine, 'text-xs text-muted-foreground')} title={group.description}>
                    {group.description}
                  </span>
                )}
              </>
            ),
          },
          {
            header: 'Source',
            width: '13rem',
            muted: true,
            cell: (group) => (
              <span className={cellLine} title={sourceLabel(group)}>
                {sourceLabel(group)}
              </span>
            ),
          },
          { header: 'Members', width: '7rem', type: 'number', cell: (group) => group.memberCount },
          {
            header: 'Workspace permissions',
            cell: (group) => {
              const roles = permissionsText(group);
              return roles ? (
                <span className={cellLine} title={roles}>
                  {roles}
                </span>
              ) : (
                <span className="text-muted-foreground">None</span>
              );
            },
          },
          { header: 'Repositories', width: '8rem', type: 'number', cell: (group) => group.repositoryCount },
        ]}
        footer={
          groups && (
            <Pager
              next={query.data?.nextCursor ? () => pager.next(query.data!.nextCursor!) : undefined}
              previous={pager.previous}
              first={pager.first}
            />
          )
        }
      />
      {creating && <CreateGroup onClose={() => setCreating(false)} />}
    </>
  );
}

function CreateGroup({ onClose }: { onClose: () => void }) {
  const scope = useSecurityScope();
  const write = useWriteAction('GroupsWrite');
  const navigate = useNavigate();
  const id = useId();
  const [name, setName] = useState('');
  const [description, setDescription] = useState('');
  const [source, setSource] = useState(() => sourceDraft());
  const claims = claimsOf(source);
  const create = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserCreateGroup({
            client: scope.client,
            signal,
            headers: scope.headers,
            body: { name: name.trim(), description: description.trim() || null, claims },
          }),
        ),
      ),
    onSuccess: (result) => {
      refreshGroups(scope);
      void navigate({ to: '/settings/groups/$groupId', params: { groupId: result.groupId } });
    },
  });
  const failure = nameFailure(create.error);
  return (
    <SettingDialog
      title="Create group"
      description={
        claims === null
          ? 'Add members, workspace permissions and repository access on the group’s page.'
          : 'Members join at their next sign-in. Add workspace permissions and repository access on the group’s page.'
      }
      action="Create group"
      pendingAction="Creating…"
      write={write}
      ready={!!name.trim() && claims !== undefined}
      pending={create.isPending}
      error={failure.other}
      errorTitle="The group was not created"
      onSubmit={() => create.mutate()}
      onClose={onClose}
    >
      <Field id={`${id}-name`} label="Name" error={failure.name}>
        <Input
          id={`${id}-name`}
          value={name}
          onChange={(event) => setName(event.target.value)}
          maxLength={200}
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
      <SourceFields draft={source} set={setSource} />
    </SettingDialog>
  );
}
