import { Fragment, useDeferredValue, useId, useState, type ReactNode } from 'react';
import { keepPreviousData, useMutation, useQuery } from '@tanstack/react-query';
import { Link, useNavigate } from '@tanstack/react-router';
import { EllipsisIcon, PlusIcon } from 'lucide-react';
import {
  browserChangeGroup,
  browserChangeGroupMembers,
  browserChangeGroupRepositories,
  browserChangeGroupSource,
  browserDeleteGroup,
  browserSetGroupRoles,
  type BrowserGroup,
  type BrowserGroupMember,
  type BrowserGroupRepositoryBinding,
  type BrowserGroupRepositoryChange,
  type BrowserGroupRepositoryRole,
  type BrowserGroupHandover,
  type BrowserGroupTenantRole,
} from '../../api/generated';
import { nameFailure, responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { useHandoff } from '../../app/handoff';
import type { SecurityScope } from '../../app/security';
import { offered, useWriteAction } from '../../app/writeAction';
import { Callout, Failure, Loading, PageTitle, Section } from '../../components/Primitives';
import { Pager, useSectionPages } from '../../components/corfedo/Pager';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { DataTable, RowLink, cellLink } from '../../components/corfedo/DataTable';
import { SearchInput } from '../../components/corfedo/SearchInput';
import { useDialog } from '../../components/corfedo/dialogs';
import { SectionChange, SettingDialog, useSettingDialog, type SettingDialogClose } from '../../components/corfedo/SettingRows';
import { Field } from '../connect/ApiKeyForm';
import { managedProfilesQuery } from '../aiSettings/queries';
import { RepositoryRoleField } from '../access/CompareRoles';
import { tenantQuery } from '../access/queries';
import { kindLabels } from '../access/Selection';
import { DirectoryLink, MemberStatus, providerOf } from '../access/managed';
import {
  administrationRoles,
  everyRepositoryRole,
  everyRepositoryRoles,
  permissionParts,
  repositoryRoleLabels,
  tenantRoleHints,
  tenantRoleLabels,
  tenantRoles,
} from '../access/roles';
import { claimsOf, clearsMembers, sourceDraft, sourceLabel, SourceFields } from './memberSource';
import { refreshGroups, groupMembersQuery, groupQuery } from './queries';
import { Button } from '@/components/ui/button';
import { Checkbox } from '@/components/ui/checkbox';
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu';
import { Input } from '@/components/ui/input';
import { Textarea } from '@/components/ui/textarea';
import { repositoryParam } from '../repositories/address';

const trail = (
  <Link to="/settings/groups" className="hover:underline">
    Groups
  </Link>
);

export const counted = (value: number | string, noun: string, plural = `${noun}s`) => `${value} ${Number(value) === 1 ? noun : plural}`;

type Panel =
  | { kind: 'edit' | 'source' | 'delete' }
  | { kind: 'remove-member'; member: BrowserGroupMember }
  | { kind: 'change-binding' | 'remove-binding'; binding: BrowserGroupRepositoryBinding };

export function GroupPage({ groupId }: { groupId: string }) {
  const scope = useSecurityScope();
  const query = useQuery(groupQuery(scope, groupId));
  if (query.isPending)
    return (
      <>
        <PageTitle title="Group" trail={trail} />
        <Loading>Loading group…</Loading>
      </>
    );
  if (query.isError)
    return (
      <>
        <PageTitle title="Group" trail={trail} />
        <Failure error={query.error} retry={() => void query.refetch()} />
      </>
    );
  return <Group entry={query.data} />;
}

function Group({ entry }: { entry: BrowserGroup }) {
  const scope = useSecurityScope();
  const writable = offered(useWriteAction('GroupsWrite'));
  const { group } = entry;
  const changed = useHandoff('groupChanged');
  const dialog = useDialog<Panel>();
  const { shown: panel, close } = dialog;
  const roles = useSettingDialog();
  const parts = permissionParts(entry.tenantRoles.map((role) => ({ role })));
  return (
    <>
      <PageTitle
        title={group.name}
        page={`${group.name} · Groups`}
        trail={trail}
        actions={
          writable && (
            <DropdownMenu>
              <DropdownMenuTrigger asChild>
                <Button variant="ghost" size="icon" aria-label={`More actions for ${group.name}`}>
                  <EllipsisIcon />
                </Button>
              </DropdownMenuTrigger>
              <DropdownMenuContent align="end" onCloseAutoFocus={dialog.menuClosed}>
                <DropdownMenuItem onSelect={() => dialog.choose({ kind: 'edit' })}>Edit</DropdownMenuItem>
                <DropdownMenuItem onSelect={() => dialog.choose({ kind: 'source' })}>Change member source</DropdownMenuItem>
                <DropdownMenuSeparator />
                <DropdownMenuItem variant="destructive" onSelect={() => dialog.choose({ kind: 'delete' })}>
                  Delete group
                </DropdownMenuItem>
              </DropdownMenuContent>
            </DropdownMenu>
          )
        }
      >
        {group.description || undefined}
      </PageTitle>
      {changed && (
        <p role="status" className="mb-4 text-muted-foreground">
          {changed}
        </p>
      )}
      {entry.handover && <Handover handover={entry.handover} />}

      <Members entry={entry} writable={writable} onRemove={(member) => dialog.open({ kind: 'remove-member', member })} />

      <Section
        title="Workspace permissions"
        className="mt-8"
        description="Every member of the group holds these permissions in the workspace."
        actions={writable && <SectionChange change={roles} label="Change workspace permissions" />}
      >
        {entry.tenantRoles.length === 0 ? (
          <p className="text-muted-foreground">No workspace permissions.</p>
        ) : (
          <div className="grid gap-4">
            <PermissionPart title="Administration" roles={parts.administration.map((x) => x.role)} />
            <PermissionPart title="Access to every repository" roles={parts.everyRepository.map((x) => x.role)} />
          </div>
        )}
      </Section>

      <RepositoryAccess
        entry={entry}
        writable={writable}
        onChange={(binding) => dialog.open({ kind: 'change-binding', binding })}
        onRemove={(binding) => dialog.open({ kind: 'remove-binding', binding })}
      />
      <AiProfiles entry={entry} />

      {panel?.kind === 'edit' && <EditGroup entry={entry} onClose={close} />}
      {panel?.kind === 'source' && <ChangeSource entry={entry} onClose={close} />}
      {panel?.kind === 'delete' && <DeleteGroup entry={entry} onClose={close} />}
      {panel?.kind === 'remove-member' && (
        <Confirm
          title={`Remove ${panel.member.name ?? 'Unnamed account'} from ${group.name}?`}
          action="Remove"
          errorTitle="The member was not removed"
          onClose={close}
          description="They lose the workspace permissions and repository access they hold through this group. Access from other sources stays."
          run={() => changeMembers(scope, entry, { remove: [panel.member.actorId] })}
        />
      )}
      {roles.open && <ChangeRoles entry={entry} onClose={roles.close} />}
      {panel?.kind === 'change-binding' && <ChangeBinding entry={entry} binding={panel.binding} onClose={close} />}
      {panel?.kind === 'remove-binding' && (
        <Confirm
          title={`Remove ${repositoryRoleLabels[panel.binding.role]} on ${panel.binding.name}?`}
          action="Remove"
          errorTitle="The role was not removed"
          onClose={close}
          description={`Members of ${group.name} lose this role on the repository. Access from other sources stays.`}
          run={() => changeRepositories(scope, entry, { remove: [{ repositoryId: panel.binding.repositoryId, role: panel.binding.role }] })}
        />
      )}
    </>
  );
}

function PermissionPart({ title, roles }: { title: string; roles: BrowserGroupTenantRole[] }) {
  if (roles.length === 0) return null;
  return (
    <div className="grid gap-2">
      <h3 className="text-sm font-medium text-muted-foreground">{title}</h3>
      <dl className="divide-y border-y">
        {roles.map((role) => (
          <div key={role} className="grid gap-x-4 gap-y-0.5 py-2.5 sm:grid-cols-[14rem_minmax(0,1fr)]">
            <dt className="font-medium">{tenantRoleLabels[role]}</dt>
            <dd className="text-muted-foreground">{tenantRoleHints[role]}</dd>
          </div>
        ))}
      </dl>
    </div>
  );
}

/** The group's members, searchable within the group; rows open the member's page. */
function Members({
  entry,
  writable,
  onRemove,
}: {
  entry: BrowserGroup;
  writable: boolean;
  onRemove: (member: BrowserGroupMember) => void;
}) {
  const scope = useSecurityScope();
  const { group } = entry;
  const [text, setText] = useState('');
  const q = useDeferredValue(text.trim());
  const pages = useSectionPages(q);
  const members = useQuery({ ...groupMembersQuery(scope, group.groupId, q, pages.cursor), placeholderData: keepPreviousData });
  const loaded = members.data?.members;
  // Members of a claims group come from sign-in, so they are not added or removed here.
  const manual = group.source === 'Manual';
  const editable = writable && manual;
  return (
    <Section
      title="Members"
      description={group.source === 'Directory' ? <DirectorySource entry={entry} /> : !manual && <SignInSource entry={entry} />}
      actions={
        editable && (
          <Button asChild variant="outline" size="sm">
            <Link to="/settings/groups/$groupId/members/add" params={{ groupId: group.groupId }}>
              <PlusIcon aria-hidden="true" />
              Add members
            </Link>
          </Button>
        )
      }
    >
      <DataTable
        caption={`Members of ${group.name}`}
        rows={loaded}
        rowKey={(member) => member.actorId}
        empty={
          q
            ? 'Nobody in this group matches.'
            : manual
              ? 'This group has no members.'
              : group.source === 'Directory'
                ? 'The identity provider has not added anyone yet.'
                : 'Nobody has joined through sign-in yet.'
        }
        pending={
          members.isError ? <Failure error={members.error} retry={() => void members.refetch()} /> : <Loading>Loading members…</Loading>
        }
        toolbar={
          (Number(group.memberCount) > 0 || q) && (
            <div className="max-w-sm">
              <SearchInput
                type="search"
                aria-label={`Search members of ${group.name}`}
                value={text}
                onValueChange={setText}
                placeholder="Search members"
                autoComplete="off"
              />
            </div>
          )
        }
        columns={[
          {
            header: 'Member',
            primary: true,
            wrap: true,
            cell: (member) => (
              <span className="inline-flex flex-wrap items-center gap-x-2 gap-y-1">
                <RowLink to="/settings/members/$actorId" params={{ actorId: member.actorId }} className="font-medium">
                  {member.name ?? 'Unnamed account'}
                </RowLink>
                <MemberStatus status={member.status} restrictionsOnly />
              </span>
            ),
          },
          { header: 'Kind', muted: true, cell: (member) => kindLabels[member.kind] },
          ...(editable
            ? [
                {
                  header: 'Actions',
                  type: 'actions' as const,
                  cell: (member: BrowserGroupMember) => (
                    <Button
                      variant="ghost"
                      size="sm"
                      aria-label={`Remove ${member.name ?? 'Unnamed account'}`}
                      onClick={() => onRemove(member)}
                    >
                      Remove
                    </Button>
                  ),
                },
              ]
            : []),
        ]}
        footer={
          <Pager next={members.data?.nextCursor ? () => pages.next(members.data.nextCursor!) : undefined} previous={pages.previous} />
        }
      />
    </Section>
  );
}

/** Where a claims group's members come from: the connection and the claim values, and when changes apply. */
function SignInSource({ entry }: { entry: BrowserGroup }) {
  return (
    <span className="grid gap-1">
      <span>
        {sourceLabel(entry.group)}: people whose groups include{' '}
        {entry.claimValues.map((value, index) => (
          <Fragment key={value}>
            {index > 0 && (index === entry.claimValues.length - 1 ? ' or ' : ', ')}
            <code className="break-all font-mono text-code">{value}</code>
          </Fragment>
        ))}
        .
      </span>
      <span>Changes apply at the person’s next sign-in. Change membership at the identity provider.</span>
    </span>
  );
}

/** A directory group: the directory names it and changes its members. */
function DirectorySource({ entry }: { entry: BrowserGroup }) {
  const directory = entry.group.sourceDirectory;
  return (
    <span className="grid gap-1">
      <span>
        {directory ? (
          <>
            Provisioned by <DirectoryLink directory={directory} />.
          </>
        ) : (
          'Provisioned by a directory.'
        )}
      </span>
      <span>
        Change its name and members in {directory ? providerOf(directory) : 'the identity provider'}. Permissions and repository access are
        managed here.
      </span>
    </span>
  );
}

/** A pending offer of the group to a provisioning directory, which takes the group over with its first write. */
function Handover({ handover }: { handover: BrowserGroupHandover }) {
  return (
    <Callout tone="info" className="mb-6" title={`Offered to ${handover.directory.connectionName} provisioning.`}>
      {handover.match === 'ObjectId'
        ? 'The directory takes the group over when it sends the group with this object ID.'
        : 'The directory takes the group over when it sends a group with this name.'}{' '}
      Its members are then replaced by the directory’s. Withdraw the offer on the Provisioning tab of{' '}
      <DirectoryLink directory={handover.directory} />.
    </Callout>
  );
}

/** Access to every repository from the group's workspace permissions, then its roles on single repositories. */
function RepositoryAccess({
  entry,
  writable,
  onChange,
  onRemove,
}: {
  entry: BrowserGroup;
  writable: boolean;
  onChange: (binding: BrowserGroupRepositoryBinding) => void;
  onRemove: (binding: BrowserGroupRepositoryBinding) => void;
}) {
  const { group } = entry;
  const everywhere = tenantRoles.filter((role) => entry.tenantRoles.includes(role) && everyRepositoryRole[role]);
  const hidden = Number(entry.hiddenRepositoryBindingCount);
  const none = everywhere.length === 0 && entry.repositoryBindings.length === 0 && hidden === 0;
  return (
    <Section
      title="Repository access"
      className="mt-8"
      actions={
        writable && (
          <Button asChild variant="outline" size="sm">
            <Link to="/settings/groups/$groupId/repositories/add" params={{ groupId: group.groupId }}>
              <PlusIcon aria-hidden="true" />
              Add repositories
            </Link>
          </Button>
        )
      }
    >
      {none ? (
        <p className="text-muted-foreground">No repository access.</p>
      ) : (
        <div className="grid gap-4">
          {everywhere.length > 0 && (
            <ul className="divide-y border-y">
              {everywhere.map((role) => (
                <li key={role} className="py-2.5">
                  <span className="font-medium">All repositories · {everyRepositoryRole[role]}</span>
                  <span className="text-muted-foreground"> ({tenantRoleLabels[role]})</span>
                </li>
              ))}
            </ul>
          )}
          {entry.repositoryBindings.length > 0 && (
            <DataTable
              caption={`Repository access of ${group.name}`}
              rows={entry.repositoryBindings}
              rowKey={(binding) => `${binding.repositoryId}:${binding.role}`}
              empty={null}
              columns={[
                {
                  header: 'Repository',
                  primary: true,
                  wrap: true,
                  cell: (binding) => (
                    <Link to="/repositories/$repository" params={{ repository: repositoryParam(binding) }} className={cellLink}>
                      {binding.name}
                    </Link>
                  ),
                },
                { header: 'Role', cell: (binding) => repositoryRoleLabels[binding.role] },
                {
                  header: 'Actions',
                  type: 'actions',
                  cell: (binding) =>
                    writable && (
                      <span className="inline-flex gap-1">
                        <Button variant="ghost" size="sm" aria-label={`Change role on ${binding.name}`} onClick={() => onChange(binding)}>
                          Change role
                        </Button>
                        <Button
                          variant="ghost"
                          size="sm"
                          aria-label={`Remove ${repositoryRoleLabels[binding.role]} on ${binding.name}`}
                          onClick={() => onRemove(binding)}
                        >
                          Remove
                        </Button>
                      </span>
                    ),
                },
              ]}
            />
          )}
          {hidden > 0 && (
            <p className="text-muted-foreground">
              {hidden === 1 ? 'One more repository role is' : `${hidden} more repository roles are`} on repositories you cannot see.
            </p>
          )}
        </div>
      )}
    </Section>
  );
}

/** The AI profiles offered to the group's members through it. */
function AiProfiles({ entry }: { entry: BrowserGroup }) {
  const scope = useSecurityScope();
  const manages = useQuery(tenantQuery(scope)).data?.permissions.includes('AiManage') ?? false;
  const profiles = useQuery({ ...managedProfilesQuery(scope), enabled: manages });
  if (!manages) return null;
  const offered = profiles.data?.profiles.filter(
    (profile) => profile.availability === 'Groups' && profile.groups.some((group) => group.groupId === entry.group.groupId),
  );
  return (
    <Section title="AI profiles" className="mt-8" description="Profiles the group’s members can choose through this group.">
      {profiles.isError ? (
        <Failure error={profiles.error} retry={() => void profiles.refetch()} />
      ) : !offered ? (
        <Loading>Loading profiles…</Loading>
      ) : offered.length === 0 ? (
        <p className="text-muted-foreground">No profile is offered through this group.</p>
      ) : (
        <ul className="divide-y border-y">
          {offered.map((profile) => (
            <li key={profile.profileId} className="py-2.5">
              <Link to="/settings/ai/profiles/$profileId" params={{ profileId: profile.profileId }} className={cellLink}>
                {profile.name}
              </Link>
            </li>
          ))}
        </ul>
      )}
    </Section>
  );
}

export function changeMembers(scope: SecurityScope, entry: BrowserGroup, change: { add?: string[]; remove?: string[] }) {
  return scope.run((signal) =>
    responseData(
      browserChangeGroupMembers({
        client: scope.client,
        signal,
        headers: scope.headers,
        path: { groupId: entry.group.groupId },
        body: { ...change, expectedRevision: entry.group.revision },
      }),
    ),
  );
}

/** Changes the group's repository roles in one change that succeeds or fails as a whole, against the workspace access revision. */
export function changeRepositories(
  scope: SecurityScope,
  entry: BrowserGroup,
  change: { add?: BrowserGroupRepositoryChange[]; remove?: BrowserGroupRepositoryChange[] },
) {
  return scope.run((signal) =>
    responseData(
      browserChangeGroupRepositories({
        client: scope.client,
        signal,
        headers: scope.headers,
        path: { groupId: entry.group.groupId },
        body: { ...change, expectedAccessRevision: entry.accessRevision },
      }),
    ),
  );
}

function ChangeBinding({ entry, binding, onClose }: { entry: BrowserGroup; binding: BrowserGroupRepositoryBinding; onClose: () => void }) {
  const scope = useSecurityScope();
  const write = useWriteAction('GroupsWrite');
  const [role, setRole] = useState<BrowserGroupRepositoryRole>(binding.role);
  const change = useGroupChange(
    () =>
      changeRepositories(scope, entry, {
        remove: [{ repositoryId: binding.repositoryId, role: binding.role }],
        add: [{ repositoryId: binding.repositoryId, role }],
      }),
    onClose,
  );
  return (
    <SettingDialog
      title={`Change the role of ${entry.group.name}`}
      description={`On ${binding.name}. Members of the group get the new role.`}
      action="Change role"
      write={write}
      ready={role !== binding.role}
      pending={change.isPending}
      error={change.error}
      errorTitle="The role was not changed"
      onSubmit={() => change.mutate()}
      onClose={onClose}
    >
      <RepositoryRoleField role={role} onChange={setRole} />
    </SettingDialog>
  );
}

/** One change of the group: it refreshes every read the group affects and closes the dialog with the change saved. */
function useGroupChange(run: () => Promise<unknown>, onClose: SettingDialogClose) {
  const scope = useSecurityScope();
  return useMutation({
    mutationFn: run,
    onSuccess: () => {
      refreshGroups(scope);
      onClose('saved');
    },
  });
}

/** A confirmed removal; it refreshes every affected read and closes, or keeps the dialog open with the reason. */
function Confirm({
  title,
  description,
  action,
  pendingAction = 'Removing…',
  errorTitle,
  run,
  onClose,
}: {
  title: string;
  description: ReactNode;
  action: string;
  pendingAction?: string;
  errorTitle: string;
  run: () => Promise<unknown>;
  onClose: () => void;
}) {
  const scope = useSecurityScope();
  const write = useWriteAction('GroupsWrite');
  const remove = useMutation({
    mutationFn: run,
    onSuccess: () => {
      refreshGroups(scope);
      onClose();
    },
  });
  return (
    <ConfirmDialog
      title={title}
      description={description}
      action={action}
      pendingAction={pendingAction}
      destructive
      pending={remove.isPending}
      write={write}
      error={remove.error ?? undefined}
      errorTitle={errorTitle}
      onConfirm={() => remove.mutate()}
      onClose={onClose}
    />
  );
}

function EditGroup({ entry, onClose }: { entry: BrowserGroup; onClose: SettingDialogClose }) {
  const scope = useSecurityScope();
  const write = useWriteAction('GroupsWrite');
  const id = useId();
  const [name, setName] = useState(entry.group.name);
  const [description, setDescription] = useState(entry.group.description ?? '');
  const trimmed = name.trim(),
    text = description.trim();
  const change = useGroupChange(
    () =>
      scope.run((signal) =>
        responseData(
          browserChangeGroup({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { groupId: entry.group.groupId },
            body: { name: trimmed, description: text || null, expectedRevision: entry.group.revision },
          }),
        ),
      ),
    onClose,
  );
  const failure = nameFailure(change.error);
  return (
    <SettingDialog
      title="Edit group"
      description="The name and description show everywhere the group appears."
      action="Save"
      write={write}
      ready={trimmed !== '' && (trimmed !== entry.group.name || text !== (entry.group.description ?? ''))}
      pending={change.isPending}
      error={failure.other}
      errorTitle="The group was not saved"
      onSubmit={() => change.mutate()}
      onClose={onClose}
    >
      <Field
        id={`${id}-name`}
        label="Name"
        error={failure.name}
        hint={entry.group.source === 'Directory' ? 'The identity provider names this group. Rename it there.' : undefined}
      >
        <Input
          id={`${id}-name`}
          value={name}
          onChange={(event) => setName(event.target.value)}
          maxLength={200}
          autoComplete="off"
          aria-invalid={!!failure.name}
          readOnly={entry.group.source === 'Directory'}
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

/**
 * Changes where the members come from. A claims source that clears the members lists them first; the group keeps its permissions, repository
 * access and AI profiles.
 */
function ChangeSource({ entry, onClose }: { entry: BrowserGroup; onClose: SettingDialogClose }) {
  const scope = useSecurityScope();
  const write = useWriteAction('GroupsWrite');
  const { group } = entry;
  const [draft, setDraft] = useState(() => sourceDraft(group, entry.claimValues));
  const claims = claimsOf(draft);
  const unchanged =
    claims === null
      ? group.source === 'Manual'
      : !!claims &&
        group.source === 'SignInClaims' &&
        claims.connectionId === group.sourceConnectionId &&
        claims.values.length === entry.claimValues.length &&
        claims.values.every((value) => entry.claimValues.includes(value));
  const clears = claims !== undefined && !unchanged && clearsMembers(group, entry.claimValues, claims) && Number(group.memberCount) > 0;
  const members = useQuery({ ...groupMembersQuery(scope, group.groupId), enabled: clears });
  const listed = members.data?.members ?? [];
  const change = useGroupChange(
    () =>
      scope.run((signal) =>
        responseData(
          browserChangeGroupSource({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { groupId: group.groupId },
            body: { claims: claims ?? null, expectedRevision: group.revision },
          }),
        ),
      ),
    onClose,
  );
  return (
    <SettingDialog
      title={`Member source of ${group.name}`}
      wide
      action="Change source"
      write={write}
      ready={claims !== undefined && !unchanged}
      pending={change.isPending}
      error={change.error}
      errorTitle="The member source was not changed"
      onSubmit={() => change.mutate()}
      onClose={onClose}
      description="The group keeps its workspace permissions, repository access and AI profiles."
    >
      <SourceFields draft={draft} set={setDraft} />
      {claims === null && group.source !== 'Manual' && <p>The current members stay, and administrators manage them here.</p>}
      {clears && (
        <div role="status" className="grid gap-2">
          <p className="font-medium">
            {counted(group.memberCount, 'member')} will be removed. They rejoin at their next sign-in when the new values list them.
          </p>
          {members.isError ? (
            <Failure className="my-0" error={members.error} retry={() => void members.refetch()} />
          ) : members.isPending ? (
            <Loading>Loading members…</Loading>
          ) : (
            <ul className="grid list-disc gap-0.5 pl-5">
              {listed.map((member) => (
                <li key={member.actorId}>{member.name ?? 'Unnamed account'}</li>
              ))}
              {Number(group.memberCount) > listed.length && (
                <li className="text-muted-foreground">and {Number(group.memberCount) - listed.length} more</li>
              )}
            </ul>
          )}
        </div>
      )}
    </SettingDialog>
  );
}

/** Replaces the group's workspace permissions, offered in the two parts of the access vocabulary; the server enforces the escalation rules. */
function ChangeRoles({ entry, onClose }: { entry: BrowserGroup; onClose: SettingDialogClose }) {
  const scope = useSecurityScope();
  const write = useWriteAction('GroupsWrite');
  const [roles, setRoles] = useState<BrowserGroupTenantRole[]>(entry.tenantRoles);
  const changed = roles.length !== entry.tenantRoles.length || roles.some((role) => !entry.tenantRoles.includes(role));
  const part = (legend: string, offered: BrowserGroupTenantRole[]) => (
    <fieldset className="grid gap-3">
      <legend className="mb-1 text-sm font-medium text-muted-foreground">{legend}</legend>
      {offered.map((role) => (
        <label key={role} className="flex items-start gap-2.5">
          <Checkbox
            className="mt-0.5"
            checked={roles.includes(role)}
            onCheckedChange={(value) => setRoles((current) => (value === true ? [...current, role] : current.filter((x) => x !== role)))}
          />
          <span className="grid gap-0.5">
            <span className="font-medium">{tenantRoleLabels[role]}</span>
            <span className="text-muted-foreground">{tenantRoleHints[role]}</span>
          </span>
        </label>
      ))}
    </fieldset>
  );
  const change = useGroupChange(
    () =>
      scope.run((signal) =>
        responseData(
          browserSetGroupRoles({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { groupId: entry.group.groupId },
            body: { roles: tenantRoles.filter((role) => roles.includes(role)), expectedRevision: entry.group.revision },
          }),
        ),
      ),
    onClose,
  );
  return (
    <SettingDialog
      title={`Workspace permissions of ${entry.group.name}`}
      description="Every member of the group holds the chosen permissions in the workspace."
      action="Save permissions"
      write={write}
      ready={changed}
      pending={change.isPending}
      error={change.error}
      errorTitle="The permissions were not saved"
      onSubmit={() => change.mutate()}
      onClose={onClose}
    >
      {part('Administration', administrationRoles)}
      {part('Access to every repository', everyRepositoryRoles)}
    </SettingDialog>
  );
}

/**
 * Deletion names what it removes from the group's current state, and the list page reports the counts the server removed. The list is shown
 * before the reads are refreshed, so the deleted group's page does not read it again.
 */
function DeleteGroup({ entry, onClose }: { entry: BrowserGroup; onClose: () => void }) {
  const scope = useSecurityScope();
  const navigate = useNavigate();
  const { group } = entry;
  const bindings = entry.repositoryBindings.length + Number(entry.hiddenRepositoryBindingCount);
  const run = async () => {
    const result = await scope.run((signal) =>
      responseData(
        browserDeleteGroup({
          client: scope.client,
          signal,
          headers: scope.headers,
          path: { groupId: group.groupId },
          body: { expectedRevision: group.revision },
        }),
      ),
    );
    await navigate({
      to: '/settings/groups',
      replace: true,
      state: {
        groupDeleted:
          `Deleted ${group.name}: ${counted(result.removedMemberCount, 'membership')}, ` +
          `${counted(result.removedTenantRoleCount, 'workspace permission')} and ${counted(result.removedRepositoryBindingCount, 'repository role')} removed.`,
      },
    });
  };
  return (
    <Confirm
      title={`Delete ${group.name}?`}
      action="Delete group"
      pendingAction="Deleting…"
      errorTitle="The group was not deleted"
      onClose={onClose}
      run={run}
      description={
        `Removes the group with its ${counted(group.memberCount, 'membership')}, ${counted(entry.tenantRoles.length, 'workspace permission')} and ` +
        `${counted(bindings, 'repository role')}. Members keep access from other sources.`
      }
    />
  );
}
