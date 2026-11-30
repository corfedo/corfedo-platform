import { useDeferredValue, useState, type ReactNode } from 'react';
import { keepPreviousData, useMutation, useQuery } from '@tanstack/react-query';
import { Link, useNavigate } from '@tanstack/react-router';
import { EllipsisIcon, PlusIcon } from 'lucide-react';
import {
  browserChangeGroupMembers,
  browserChangeRepositoryAccess,
  browserGroup,
  browserRevokeClientConnection,
  browserSetMemberApiKeyPolicy,
  type BrowserAccessSource,
  type BrowserClientConnection,
  type BrowserGroupRepositoryRole,
  type BrowserMemberDetail,
  type BrowserMemberGroup,
  type BrowserMemberRepositoryAccess,
  type BrowserPersonalApiKeyOverride,
} from '../../api/generated';
import { responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import type { SecurityScope } from '../../app/security';
import { offered, useWriteAction } from '../../app/writeAction';
import { Failure, Loading, PageTitle, Section } from '../../components/Primitives';
import { Pager, useSectionPages } from '../../components/corfedo/Pager';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { DataTable, cellLink } from '../../components/corfedo/DataTable';
import { SearchInput } from '../../components/corfedo/SearchInput';
import { useDialog } from '../../components/corfedo/dialogs';
import { SelectSetting, SettingDialog, SettingRow, SettingRows } from '../../components/corfedo/SettingRows';
import { formatDate, formatDateTime } from '../../lib/time';
import { actorLimitQuery, limitsQuery, managedProfilesQuery } from '../aiSettings/queries';
import { formatMoney } from '../aiSettings/model';
import { connectionName, revokeConsequence } from '../connect/connections';
import { RepositoryRoleField } from './CompareRoles';
import { ChangeRole, ChangeState, RemoveMember, refreshAccess } from './MemberDialogs';
import { DirectoryLink, MemberStatus, hasAccess, providerOf, suspendedHere } from './managed';
import { apiKeyPolicyQuery, memberConnectionsQuery, memberQuery, memberRepositoryAccessQuery, tenantQuery } from './queries';
import {
  permissionParts,
  remainingAccess,
  repositoryRoleLabels,
  repositoryRoles,
  sourceOrigin,
  sourceRole,
  sourceText,
  tenantRoleHints,
  tenantRoleLabels,
} from './roles';
import { SingleSelect, useGroupSource, type Choice } from './Selection';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu';
import { repositoryParam } from '../repositories/address';

const trail = (
  <Link to="/settings/members" className="hover:underline">
    Members
  </Link>
);
const memberName = (detail: BrowserMemberDetail) => detail.member.displayName || 'Unnamed account';

/**
 * `/settings/members/:actorId`: who the member is, how they sign in, their groups,
 * workspace permissions, repository access, AI profiles and client access. Each section is shown with the permission that reads it.
 */
export function MemberPage({ actorId }: { actorId: string }) {
  const scope = useSecurityScope();
  const query = useQuery(memberQuery(scope, actorId));
  if (query.isPending)
    return (
      <>
        <PageTitle title="Member" trail={trail} />
        <Loading>Loading member…</Loading>
      </>
    );
  if (query.isError)
    return (
      <>
        <PageTitle title="Member" trail={trail} />
        <Failure error={query.error} retry={() => void query.refetch()} />
      </>
    );
  return <Member detail={query.data} />;
}

type Panel = { kind: 'role' | 'state' | 'remove' | 'add-group' } | { kind: 'leave-group'; group: BrowserMemberGroup };

function Member({ detail }: { detail: BrowserMemberDetail }) {
  const scope = useSecurityScope();
  const navigate = useNavigate();
  const permissions = useQuery(tenantQuery(scope)).data?.permissions ?? [];
  const may = (permission: string) => permissions.includes(permission);
  const write = {
    members: offered(useWriteAction('MembersWrite')),
    groups: offered(useWriteAction('GroupsWrite')),
    clients: offered(useWriteAction('ClientApplicationsWrite')),
  };
  const { member } = detail;
  const name = memberName(detail);
  const self = member.actorId === scope.session.actorId;
  const dialog = useDialog<Panel>();
  const panel = dialog.shown;
  const close = dialog.close;
  const writable = write.members;
  const person = !member.isServiceAccount;
  const managing = member.managingDirectory;
  return (
    <>
      <PageTitle
        title={name}
        page={`${name} · Members`}
        trail={trail}
        actions={
          writable && (
            <>
              {person && (
                <Button variant="outline" onClick={() => dialog.open({ kind: 'role' })}>
                  {member.role === 'Administrator' ? 'Make member' : 'Make administrator'}
                </Button>
              )}
              <DropdownMenu>
                <DropdownMenuTrigger asChild>
                  <Button variant="ghost" size="icon" aria-label={`More actions for ${name}`}>
                    <EllipsisIcon />
                  </Button>
                </DropdownMenuTrigger>
                <DropdownMenuContent align="end" onCloseAutoFocus={dialog.menuClosed}>
                  <DropdownMenuItem onSelect={() => dialog.choose({ kind: 'state' })}>
                    {managing
                      ? suspendedHere(member.status)
                        ? 'Restore in Corfedo'
                        : 'Suspend in Corfedo'
                      : suspendedHere(member.status)
                        ? 'Restore'
                        : 'Suspend'}
                  </DropdownMenuItem>
                  {person && (
                    <>
                      <DropdownMenuSeparator />
                      {managing ? (
                        <DropdownMenuItem disabled className="flex-col items-start gap-0.5">
                          <span>Remove from workspace</span>
                          <span className="text-xs">Remove them in {providerOf(managing)}</span>
                        </DropdownMenuItem>
                      ) : (
                        <DropdownMenuItem variant="destructive" onSelect={() => dialog.choose({ kind: 'remove' })}>
                          Remove from workspace
                        </DropdownMenuItem>
                      )}
                    </>
                  )}
                </DropdownMenuContent>
              </DropdownMenu>
            </>
          )
        }
      >
        <span className="inline-flex flex-wrap items-center gap-x-2 gap-y-1">
          <span className="break-all">{member.isServiceAccount ? 'Service account' : (member.email ?? 'No email from sign-in')}</span>
          <MemberStatus status={member.status} managing={managing} />
          {member.role === 'Administrator' && <Badge>Administrator</Badge>}
          {self && <Badge>You</Badge>}
        </span>
      </PageTitle>

      <Section title="Sign-in">
        <p>
          {member.isServiceAccount ? (
            'Service accounts use API keys.'
          ) : member.lastSignInAt ? (
            <>
              Last signed in {member.signInConnectionName ? <>with {member.signInConnectionName} </> : ''}on{' '}
              <time dateTime={member.lastSignInAt} title={formatDateTime(member.lastSignInAt)}>
                {formatDate(member.lastSignInAt)}
              </time>
              .
            </>
          ) : (
            'No workspace sign-in yet.'
          )}
        </p>
        {managing && <ManagedMember member={member} />}
        {member.status.includes('NotProvisioned') && (
          <p className="mt-3 text-muted-foreground">
            An identity provider requires provisioning and has not provisioned them.
            {member.status.length === 1 && ' They get access once it does.'}
          </p>
        )}
      </Section>

      {may('GroupsRead') && (
        <Section
          title="Groups"
          actions={
            write.groups && (
              <Button variant="outline" size="sm" onClick={() => dialog.open({ kind: 'add-group' })}>
                <PlusIcon aria-hidden="true" />
                Add to group
              </Button>
            )
          }
        >
          <DataTable
            caption={`Groups of ${name}`}
            rows={member.groups}
            rowKey={(group) => group.groupId}
            empty="Not in any group."
            columns={[
              {
                header: 'Group',
                primary: true,
                cell: (group) => (
                  <Link to="/settings/groups/$groupId" params={{ groupId: group.groupId }} className={cellLink}>
                    {group.name}
                  </Link>
                ),
              },
              {
                header: 'Actions',
                type: 'actions',
                cell: (group) =>
                  write.groups &&
                  group.source === 'Manual' && (
                    <Button
                      variant="ghost"
                      size="sm"
                      aria-label={`Remove from ${group.name}`}
                      onClick={() => dialog.open({ kind: 'leave-group', group })}
                    >
                      Remove
                    </Button>
                  ),
              },
            ]}
          />
        </Section>
      )}

      <WorkspacePermissions detail={detail} onAdd={write.groups ? () => dialog.open({ kind: 'add-group' }) : undefined} />
      <RepositoryAccess detail={detail} />
      {may('AiManage') && <AiSection detail={detail} />}
      {may('ClientApplicationsRead') && <ClientAccess detail={detail} writable={write.clients} />}

      {panel?.kind === 'role' && <ChangeRole member={member} revision={detail.accessRevision} onClose={close} />}
      {panel?.kind === 'state' && <ChangeState member={member} revision={detail.accessRevision} onClose={close} />}
      {panel?.kind === 'remove' && (
        <RemoveMember
          member={member}
          revision={detail.accessRevision}
          onClose={close}
          onRemoved={() =>
            navigate({ to: '/settings/members', replace: true, state: { memberRemoved: `Removed ${name} from this workspace.` } })
          }
        />
      )}
      {panel?.kind === 'add-group' && <AddToGroup detail={detail} onClose={close} />}
      {panel?.kind === 'leave-group' && <LeaveGroup detail={detail} group={panel.group} onClose={close} />}
    </>
  );
}

/** Who manages a provisioned member and where each change is made. */
function ManagedMember({ member }: { member: BrowserMemberDetail['member'] }) {
  const managing = member.managingDirectory!;
  const provider = providerOf(managing);
  return (
    <div className="mt-3 grid gap-1">
      <p>
        Managed by <DirectoryLink directory={managing} />. Change their name and email, or deactivate or remove them, in {provider}.
      </p>
      <p className="text-muted-foreground">
        {member.status.includes('DirectoryDeactivated')
          ? `${provider} deactivated them. They regain access when ${provider} activates them${suspendedHere(member.status) ? ' and they are restored in Corfedo' : ''}.`
          : suspendedHere(member.status)
            ? `They are suspended in Corfedo. ${provider} activating them does not restore them.`
            : 'Suspending them in Corfedo keeps them out even while the identity provider keeps them active.'}
      </p>
    </div>
  );
}

/** Changes one group's members against the group's current revision, read just before the change. */
function changeGroupMembers(scope: SecurityScope, groupId: string, change: { add?: string[]; remove?: string[] }) {
  return scope.run(async (signal) => {
    const { group } = await responseData(browserGroup({ client: scope.client, signal, path: { groupId } }));
    return responseData(
      browserChangeGroupMembers({
        client: scope.client,
        signal,
        headers: scope.headers,
        path: { groupId },
        body: { ...change, expectedRevision: group.revision },
      }),
    );
  });
}

function AddToGroup({ detail, onClose }: { detail: BrowserMemberDetail; onClose: () => void }) {
  const scope = useSecurityScope();
  const write = useWriteAction('GroupsWrite');
  const groups = useGroupSource();
  const [group, setGroup] = useState<Choice>();
  const joined = new Set(detail.member.groups.map((x) => x.groupId));
  const add = useMutation({
    mutationFn: () => changeGroupMembers(scope, group!.id, { add: [detail.member.actorId] }),
    onSuccess: () => {
      refreshAccess(scope);
      onClose();
    },
  });
  return (
    <SettingDialog
      title={`Add ${memberName(detail)} to a group`}
      description="They get the group’s workspace permissions and repository access."
      wide
      action="Add to group"
      pendingAction="Adding…"
      write={write}
      ready={!!group}
      pending={add.isPending}
      error={add.error}
      errorTitle="The member was not added"
      onSubmit={() => add.mutate()}
      onClose={onClose}
    >
      <SingleSelect
        label="Group"
        source={groups}
        value={group}
        onChange={setGroup}
        mark={(choice) => (joined.has(choice.id) ? { label: 'Already a member', disabled: true } : undefined)}
      />
    </SettingDialog>
  );
}

function LeaveGroup({ detail, group, onClose }: { detail: BrowserMemberDetail; group: BrowserMemberGroup; onClose: () => void }) {
  const scope = useSecurityScope();
  const write = useWriteAction('GroupsWrite');
  const remove = useMutation({
    mutationFn: () => changeGroupMembers(scope, group.groupId, { remove: [detail.member.actorId] }),
    onSuccess: () => {
      refreshAccess(scope);
      onClose();
    },
  });
  return (
    <ConfirmDialog
      write={write}
      title={`Remove ${memberName(detail)} from ${group.name}?`}
      description={
        <p>They lose the workspace permissions and repository access they hold through {group.name}. Access from other sources stays.</p>
      }
      action="Remove"
      pendingAction="Removing…"
      destructive
      pending={remove.isPending}
      error={remove.error ?? undefined}
      errorTitle="The member was not removed from the group"
      onConfirm={() => remove.mutate()}
      onClose={onClose}
    />
  );
}

/** Administrator, or each workspace permission with its source group, in the two parts of the access vocabulary. */
function WorkspacePermissions({ detail, onAdd }: { detail: BrowserMemberDetail; onAdd?: () => void }) {
  const parts = permissionParts(detail.tenantRoles);
  const part = (title: string, held: typeof detail.tenantRoles) =>
    held.length > 0 && (
      <div className="grid gap-2">
        <h3 className="text-sm font-medium text-muted-foreground">{title}</h3>
        <dl className="divide-y border-y">
          {held.map((entry, index) => (
            <div key={`${entry.role}:${index}`} className="grid gap-x-4 gap-y-0.5 py-2.5 sm:grid-cols-[14rem_minmax(0,1fr)]">
              <dt className="font-medium">
                {tenantRoleLabels[entry.role]}
                <span className="block text-sm font-normal text-muted-foreground">
                  {entry.group ? (
                    <>
                      Through{' '}
                      <Link to="/settings/groups/$groupId" params={{ groupId: entry.group.groupId }} className={cellLink}>
                        {entry.group.name}
                      </Link>
                    </>
                  ) : (
                    'Direct'
                  )}
                </span>
              </dt>
              <dd className="text-muted-foreground">{tenantRoleHints[entry.role]}</dd>
            </div>
          ))}
        </dl>
      </div>
    );
  return (
    <Section
      title="Workspace permissions"
      actions={
        onAdd && (
          <Button variant="outline" size="sm" onClick={onAdd}>
            Add to group
          </Button>
        )
      }
      description={detail.member.role !== 'Administrator' ? 'Workspace permissions are held through groups.' : undefined}
    >
      {detail.member.role === 'Administrator' ? (
        <p>Administrator: every permission in this workspace.</p>
      ) : detail.tenantRoles.length === 0 ? (
        <p className="text-muted-foreground">No workspace permissions.</p>
      ) : (
        <div className="grid gap-4">
          {part('Administration', parts.administration)}
          {part('Access to every repository', parts.everyRepository)}
        </div>
      )}
    </Section>
  );
}

const roleRank = (role?: BrowserGroupRepositoryRole | null) => (role ? repositoryRoles.indexOf(role) : -1);
/** The highest repository role among the sources. */
const effectiveRole = (sources: BrowserAccessSource[]) =>
  sources.reduce<BrowserGroupRepositoryRole | undefined>(
    (best, source) => (roleRank(source.repositoryRole) > roleRank(best) ? source.repositoryRole! : best),
    undefined,
  );

type AccessPanel = { kind: 'change' | 'remove'; row: BrowserMemberRepositoryAccess; role: BrowserGroupRepositoryRole } | null;

/** Access every repository gets, then the single repositories with access, searchable and paged. */
function RepositoryAccess({ detail }: { detail: BrowserMemberDetail }) {
  const scope = useSecurityScope();
  const [text, setText] = useState('');
  const q = useDeferredValue(text.trim());
  const pages = useSectionPages(q);
  const query = useQuery({
    ...memberRepositoryAccessQuery(scope, detail.member.actorId, q, pages.cursor),
    placeholderData: keepPreviousData,
  });
  const [panel, setPanel] = useState<AccessPanel>(null);
  const first = query.data;
  const rows = first?.repositories;
  const hidden = Number(first?.hiddenRepositoryCount ?? 0);
  const name = memberName(detail);
  const direct = (row: BrowserMemberRepositoryAccess) => row.sources.filter((source) => source.kind === 'Direct' && source.repositoryRole);
  return (
    <Section title="Repository access">
      {query.isError && !first ? (
        <Failure error={query.error} retry={() => void query.refetch()} />
      ) : !first ? (
        <Loading>Loading repository access…</Loading>
      ) : (
        <div className="grid gap-4">
          {!hasAccess(first.status) && (
            <p className="text-warning">{name} has no access now, so none of this applies until access returns.</p>
          )}
          {first.everywhere.length > 0 && (
            <ul className="divide-y border-y">
              {first.everywhere.map((source, index) => (
                <li key={index} className="grid gap-x-4 gap-y-0.5 py-2.5 sm:grid-cols-[14rem_minmax(0,1fr)]">
                  <span className="font-medium">All repositories · {sourceRole(source)}</span>
                  <span className="text-muted-foreground">{sourceOrigin(source)}</span>
                </li>
              ))}
            </ul>
          )}
          <div className="max-w-sm">
            <SearchInput
              type="search"
              aria-label="Search repositories"
              value={text}
              onValueChange={setText}
              placeholder="Search repositories"
              autoComplete="off"
            />
          </div>
          <DataTable
            caption={`Repository access of ${name}`}
            rows={rows}
            rowKey={(row) => row.repositoryId}
            empty={
              q
                ? 'No repository matches.'
                : first.everywhere.length > 0 || hidden > 0
                  ? 'No access to single repositories.'
                  : 'No repository access.'
            }
            columns={[
              {
                header: 'Repository',
                primary: true,
                wrap: true,
                cell: (row) => (
                  <Link to="/repositories/$repository" params={{ repository: repositoryParam(row) }} className={cellLink}>
                    {row.name}
                  </Link>
                ),
              },
              {
                header: 'Role',
                cell: (row) => {
                  const role = effectiveRole(row.sources);
                  return role ? repositoryRoleLabels[role] : '—';
                },
              },
              { header: 'Sources', wrap: true, muted: true, cell: (row) => row.sources.map(sourceText).join(', ') },
              {
                header: 'Actions',
                type: 'actions',
                cell: (row) =>
                  direct(row).map((source) => (
                    <span key={source.repositoryRole} className="inline-flex gap-1">
                      <Button
                        variant="ghost"
                        size="sm"
                        aria-label={`Change the direct role on ${row.name}`}
                        onClick={() => setPanel({ kind: 'change', row, role: source.repositoryRole! })}
                      >
                        Change role
                      </Button>
                      <Button
                        variant="ghost"
                        size="sm"
                        aria-label={`Remove the direct role on ${row.name}`}
                        onClick={() => setPanel({ kind: 'remove', row, role: source.repositoryRole! })}
                      >
                        Remove
                      </Button>
                    </span>
                  )),
              },
            ]}
            footer={<Pager next={first?.nextCursor ? () => pages.next(first.nextCursor!) : undefined} previous={pages.previous} />}
          />
          {hidden > 0 && (
            <p className="text-muted-foreground">
              {hidden === 1 ? 'One more repository is' : `${hidden} more repositories are`} not shown because you do not administer{' '}
              {hidden === 1 ? 'it' : 'them'}.
            </p>
          )}
        </div>
      )}
      {panel?.kind === 'change' && (
        <ChangeDirectRole
          name={name}
          actorId={detail.member.actorId}
          row={panel.row}
          role={panel.role}
          revision={first!.accessRevision}
          onClose={() => setPanel(null)}
        />
      )}
      {panel?.kind === 'remove' && (
        <RemoveDirectRole
          name={name}
          actorId={detail.member.actorId}
          row={panel.row}
          role={panel.role}
          everywhere={first!.everywhere}
          revision={first!.accessRevision}
          onClose={() => setPanel(null)}
        />
      )}
    </Section>
  );
}

type Binding = { kind: 'User'; id: string; role: BrowserGroupRepositoryRole };

function useDirectChange(repositoryId: string, revision: string, onClose: () => void) {
  const scope = useSecurityScope();
  return useMutation({
    mutationFn: (change: { add?: Binding[]; remove?: Binding[] }) =>
      scope.run((signal) =>
        responseData(
          browserChangeRepositoryAccess({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { repositoryId },
            body: { ...change, expectedAccessRevision: revision },
          }),
        ),
      ),
    onSuccess: () => {
      refreshAccess(scope);
      onClose();
    },
  });
}

function ChangeDirectRole({
  name,
  actorId,
  row,
  role,
  revision,
  onClose,
}: {
  name: string;
  actorId: string;
  row: BrowserMemberRepositoryAccess;
  role: BrowserGroupRepositoryRole;
  revision: string;
  onClose: () => void;
}) {
  const write = useWriteAction();
  const [next, setNext] = useState(role);
  const change = useDirectChange(row.repositoryId, revision, onClose);
  return (
    <SettingDialog
      title={`Change the direct role of ${name}`}
      description={`On ${row.name}. Access from other sources stays.`}
      action="Change role"
      write={write}
      ready={next !== role}
      pending={change.isPending}
      error={change.error}
      errorTitle="The role was not changed"
      onSubmit={() => change.mutate({ remove: [{ kind: 'User', id: actorId, role }], add: [{ kind: 'User', id: actorId, role: next }] })}
      onClose={onClose}
    >
      <RepositoryRoleField role={next} onChange={setNext} />
    </SettingDialog>
  );
}

/** Removal says what remains: the row's other sources and the access every repository gets. */
function RemoveDirectRole({
  name,
  actorId,
  row,
  role,
  everywhere,
  revision,
  onClose,
}: {
  name: string;
  actorId: string;
  row: BrowserMemberRepositoryAccess;
  role: BrowserGroupRepositoryRole;
  everywhere: BrowserAccessSource[];
  revision: string;
  onClose: () => void;
}) {
  const write = useWriteAction();
  const change = useDirectChange(row.repositoryId, revision, onClose);
  return (
    <ConfirmDialog
      write={write}
      title={`Remove the direct ${repositoryRoleLabels[role]} role on ${row.name}?`}
      description={<p>{remainingAccess(name, role, [...row.sources, ...everywhere])}</p>}
      action="Remove"
      pendingAction="Removing…"
      destructive
      pending={change.isPending}
      error={change.error ?? undefined}
      errorTitle="The role was not removed"
      onConfirm={() => change.mutate({ remove: [{ kind: 'User', id: actorId, role }] })}
      onClose={onClose}
    />
  );
}

/**
 * The profiles available to the member and why: every profile for an administrator or AI administrator, otherwise profiles for all
 * members and profiles of their groups. The spending limit is the member's own limit, or the workspace's limit for each member.
 */
function AiSection({ detail }: { detail: BrowserMemberDetail }) {
  const scope = useSecurityScope();
  const profiles = useQuery(managedProfilesQuery(scope));
  const limits = useQuery(limitsQuery(scope));
  const own = useQuery(actorLimitQuery(scope, detail.member.actorId));
  const groups = new Set(detail.member.groups.map((group) => group.groupId));
  const everyProfile =
    detail.member.role === 'Administrator'
      ? 'Every profile as a workspace administrator'
      : detail.tenantRoles.some((entry) => entry.role === 'AiAdministrator')
        ? 'Every profile as AI administrator'
        : undefined;
  const available = (profiles.data?.profiles ?? []).flatMap((profile) => {
    if (everyProfile) return [{ profile, why: everyProfile }];
    if (profile.availability === 'AllMembers') return [{ profile, why: 'All members' }];
    const through = profile.groups.filter((group) => groups.has(group.groupId)).map((group) => group.name);
    return through.length ? [{ profile, why: `Through ${through.join(', ')}` }] : [];
  });
  const each = limits.data?.actorMonthlyLimit;
  const limit =
    limits.isError || own.isError
      ? 'Not available'
      : !limits.data || !own.data
        ? 'Loading…'
        : own.data.monthlyLimit != null
          ? `${formatMoney(own.data.monthlyLimit)} · Their own limit`
          : each == null
            ? 'No limit'
            : `${formatMoney(each)} · The limit for each member`;
  return (
    <Section title="AI">
      <div className="grid gap-4">
        {profiles.isError ? (
          <Failure error={profiles.error} retry={() => void profiles.refetch()} />
        ) : !profiles.data ? (
          <Loading>Loading profiles…</Loading>
        ) : (
          <DataTable
            caption={`AI profiles available to ${memberName(detail)}`}
            rows={available}
            rowKey={(entry) => entry.profile.profileId}
            empty="No AI profile is available to them."
            columns={[
              {
                header: 'Profile',
                primary: true,
                cell: (entry) => (
                  <Link to="/settings/ai/profiles/$profileId" params={{ profileId: entry.profile.profileId }} className={cellLink}>
                    {entry.profile.name}
                  </Link>
                ),
              },
              { header: 'Available', muted: true, wrap: true, cell: (entry) => entry.why },
            ]}
          />
        )}
        <SettingRows>
          <SettingRow
            name="Monthly spending limit"
            value={limit}
            action={
              <Button asChild variant="outline" size="sm">
                <Link to="/settings/ai/limits">Change</Link>
              </Button>
            }
          />
        </SettingRows>
      </div>
    </Section>
  );
}

/** Personal API keys as a setting row, then the member's signed-in clients and API keys with Revoke. */
function ClientAccess({ detail, writable }: { detail: BrowserMemberDetail; writable: boolean }) {
  const scope = useSecurityScope();
  const policy = useQuery(apiKeyPolicyQuery(scope));
  const pages = useSectionPages(null);
  const connections = useQuery({
    ...memberConnectionsQuery(scope, detail.member.actorId, pages.cursor),
    placeholderData: keepPreviousData,
  });
  const [revoking, setRevoking] = useState<BrowserClientConnection>();
  const current = detail.member.personalApiKeys;
  const effective = current === 'Inherit' ? policy.data?.personalKeysEnabled : current === 'Allowed';
  const value =
    effective === undefined
      ? 'Whether they can create their own API keys.'
      : effective
        ? 'They can create their own API keys.'
        : 'They cannot create their own API keys.';
  const rows = connections.data?.connections;
  return (
    <Section title="Client access">
      <div className="grid gap-4">
        {!detail.member.isServiceAccount && (
          <SettingRows>
            <ApiKeyOverride detail={detail} value={value} workspace={policy.data?.personalKeysEnabled} />
          </SettingRows>
        )}
        <DataTable
          caption={`Clients and API keys of ${memberName(detail)}`}
          rows={rows}
          rowKey={(row) => row.clientConnectionId}
          empty="No signed-in clients or API keys."
          pending={
            connections.isError ? (
              <Failure error={connections.error} retry={() => void connections.refetch()} />
            ) : (
              <Loading>Loading connections…</Loading>
            )
          }
          columns={[
            {
              header: 'Client or key',
              primary: true,
              cell: (row) => (
                <>
                  <span className="font-medium">{connectionName(row)}</span>
                  <span className="block text-xs text-muted-foreground">{row.kind === 'ApiKey' ? 'API key' : 'Signed-in client'}</span>
                </>
              ),
            },
            { header: 'Status', cell: (row) => <Badge variant={row.status === 'Active' ? 'success' : undefined}>{row.status}</Badge> },
            { header: 'Created', type: 'date', cell: (row) => formatDate(row.createdAt) },
            { header: 'Last used', type: 'date', cell: (row) => (row.lastUsedAt ? formatDate(row.lastUsedAt) : 'Never') },
            {
              header: 'Actions',
              type: 'actions',
              cell: (row) =>
                writable &&
                row.status === 'Active' && (
                  <Button variant="ghost" size="sm" aria-label={`Revoke ${connectionName(row)}`} onClick={() => setRevoking(row)}>
                    Revoke
                  </Button>
                ),
            },
          ]}
          footer={
            <Pager
              next={connections.data?.nextCursor ? () => pages.next(connections.data.nextCursor!) : undefined}
              previous={pages.previous}
            />
          }
        />
      </div>
      {revoking && <RevokeConnection connection={revoking} onClose={() => setRevoking(undefined)} />}
    </Section>
  );
}

/** The member's own Personal API keys setting; `workspace` is whether the workspace's setting, which Workspace default follows, allows keys. */
function ApiKeyOverride({ detail, value, workspace }: { detail: BrowserMemberDetail; value: ReactNode; workspace?: boolean }) {
  const scope = useSecurityScope();
  const write = useWriteAction('ClientApplicationsWrite');
  const save = useMutation({
    mutationFn: (choice: BrowserPersonalApiKeyOverride) =>
      scope.run((signal) =>
        responseData(
          browserSetMemberApiKeyPolicy({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { actorId: detail.member.actorId },
            body: { personalApiKeys: choice, expectedAccessRevision: detail.accessRevision },
          }),
        ),
      ),
    onSuccess: () => refreshAccess(scope),
  });
  const options: { value: BrowserPersonalApiKeyOverride; label: string }[] = [
    {
      value: 'Inherit',
      label: workspace === undefined ? 'Workspace default' : `Workspace default (${workspace ? 'allowed' : 'not allowed'})`,
    },
    { value: 'Allowed', label: 'Allowed' },
    { value: 'Denied', label: 'Not allowed' },
  ];
  return (
    <SelectSetting
      name="Personal API keys"
      description={value}
      value={detail.member.personalApiKeys}
      options={options}
      write={write}
      save={save}
    />
  );
}

function RevokeConnection({ connection, onClose }: { connection: BrowserClientConnection; onClose: () => void }) {
  const scope = useSecurityScope();
  const write = useWriteAction('ClientApplicationsWrite');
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
      refreshAccess(scope);
      onClose();
    },
  });
  return (
    <ConfirmDialog
      write={write}
      title={`Revoke ${connectionName(connection)}?`}
      description={<p>{revokeConsequence(connection)} Revoking cannot be undone.</p>}
      action={connection.kind === 'ApiKey' ? 'Revoke key' : 'Revoke client'}
      pendingAction="Revoking…"
      destructive
      pending={revoke.isPending}
      error={revoke.error ?? undefined}
      errorTitle={connection.kind === 'ApiKey' ? 'The key was not revoked' : 'The client was not revoked'}
      onConfirm={() => revoke.mutate()}
      onClose={onClose}
    />
  );
}
