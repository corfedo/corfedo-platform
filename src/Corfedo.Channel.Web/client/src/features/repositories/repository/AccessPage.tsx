import { useState, type ReactNode } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { PlusIcon } from 'lucide-react';
import {
  browserChangeRepositoryAccess,
  browserExplainRepositoryAccess,
  type BrowserAccessSubject,
  type BrowserGroupRepositoryRole,
  type BrowserRepositoryAccess,
  type BrowserRepositoryBinding,
  type BrowserRepositoryBindingChange,
} from '../../../api/generated';
import { BrowserError, responseData } from '../../../api/http';
import { useSecurityScope } from '../../../app/context';
import { offered, useWriteAction } from '../../../app/writeAction';
import type { SecurityScope } from '../../../app/security';
import { Failure, Loading, Section } from '../../../components/Primitives';
import { ConfirmDialog } from '../../../components/corfedo/ConfirmDialog';
import { DataTable, cellLink } from '../../../components/corfedo/DataTable';
import { useDialog } from '../../../components/corfedo/dialogs';
import { SettingDialog } from '../../../components/corfedo/SettingRows';
import { RepositoryRoleField } from '../../access/CompareRoles';
import { SingleSelect, useRepositoryCandidateSource, type Choice } from '../../access/Selection';
import { everyRepositoryRole, remainingAccess, repositoryRoleLabels, tenantRoleLabels } from '../../access/roles';
import { tenantQuery } from '../../access/queries';
import { repositoryAccessQuery } from '../data/queries';
import { useRepository } from './context';
import { Button } from '@/components/ui/button';

/** Refreshes every access read after an access change; the scope may have been left meanwhile. */
function refreshAccess(scope: SecurityScope) {
  if (!scope.signal.aborted) void scope.queries.invalidateQueries({ queryKey: scope.key });
}

/** What a failed access change did not do; a refusal names its reason. */
const changeFailed = (error: unknown, otherwise: string) =>
  error instanceof BrowserError && error.status === 403 ? 'You cannot change access to this repository' : otherwise;
const subjectName = (subject: BrowserAccessSubject) => subject.name ?? (subject.kind === 'Group' ? 'Unnamed group' : 'Unnamed account');
const kindText = { User: 'Member', ServiceAccount: 'Service account', Group: 'Group' } as const;
const row = 'grid gap-x-4 gap-y-0.5 py-2.5 sm:grid-cols-[14rem_minmax(0,1fr)]';

export function AccessPage() {
  const scope = useSecurityScope();
  const repository = useRepository();
  const write = useWriteAction('AdministrationWrite', repository.permissions);
  const query = useQuery(repositoryAccessQuery(scope, repository.repositoryId));
  if (query.isPending) return <Loading>Loading access…</Loading>;
  if (query.isError) return <Failure error={query.error} retry={() => void query.refetch()} />;
  return <Access access={query.data} name={repository.name} writable={offered(write)} />;
}

type Panel = { kind: 'add' } | { kind: 'change' | 'remove'; binding: BrowserRepositoryBinding };

/** The repository's access in the access vocabulary: workspace-wide access, then direct access with Add access, Change role and Remove. */
function Access({ access, name, writable }: { access: BrowserRepositoryAccess; name: string; writable: boolean }) {
  const scope = useSecurityScope();
  const permissions = useQuery(tenantQuery(scope)).data?.permissions ?? [];
  const dialog = useDialog<Panel>();
  const { shown: panel, close } = dialog;
  const administrators = Number(access.administratorCount);
  const hiddenBindings = Number(access.bindingCount) - access.bindings.length;
  const hiddenRoles = Number(access.tenantRoleBindingCount) - access.tenantRoleBindings.length;
  const subject = (value: BrowserAccessSubject) =>
    value.kind === 'Group' ? (
      permissions.includes('GroupsRead') ? (
        <Link to="/settings/groups/$groupId" params={{ groupId: value.id }} className={cellLink}>
          {subjectName(value)}
        </Link>
      ) : (
        <span className="font-medium">{subjectName(value)}</span>
      )
    ) : value.kind === 'ServiceAccount' ? (
      permissions.includes('ServiceAccountsRead') ? (
        <Link to="/settings/service-accounts/$actorId" params={{ actorId: value.id }} className={cellLink}>
          {subjectName(value)}
        </Link>
      ) : (
        <span className="font-medium">{subjectName(value)}</span>
      )
    ) : permissions.includes('MembersRead') ? (
      <Link to="/settings/members/$actorId" params={{ actorId: value.id }} className={cellLink}>
        {subjectName(value)}
      </Link>
    ) : (
      <span className="font-medium">{subjectName(value)}</span>
    );
  return (
    <>
      <Section title="Workspace-wide access" description="Access that applies to every repository in the workspace.">
        <dl className="divide-y border-y">
          <div className={row}>
            <dt className="font-medium">Workspace administrators</dt>
            <dd className="text-muted-foreground">
              {administrators === 1 ? '1 administrator has' : `${administrators} administrators have`} every repository permission.
            </dd>
          </div>
          <div className={row}>
            <dt className="font-medium">Default repository role</dt>
            <dd className="text-muted-foreground">
              {access.baseRole === 'Reader'
                ? 'Every person in the workspace is a Reader of every repository.'
                : 'None. People need access of their own or through a group.'}{' '}
              Set in{' '}
              <Link to="/settings/workspace" className="link">
                General settings
              </Link>
              .
            </dd>
          </div>
          {access.tenantRoleBindings.map((binding) => (
            <div key={`${binding.subject.kind}:${binding.subject.id}:${binding.role}`} className={row}>
              <dt>{subject(binding.subject)}</dt>
              <dd className="text-muted-foreground">
                All repositories · {everyRepositoryRole[binding.role] ?? tenantRoleLabels[binding.role]} ({tenantRoleLabels[binding.role]})
              </dd>
            </div>
          ))}
        </dl>
        {hiddenRoles > 0 && (
          <p className="mt-3 text-muted-foreground">
            {hiddenRoles === 1 ? 'One more workspace permission is' : `${hiddenRoles} more workspace permissions are`} not listed.
          </p>
        )}
      </Section>

      <Section
        title="Direct access"
        className="mt-8"
        description="Members, groups and service accounts with a role on this repository."
        actions={
          writable && (
            <Button variant="outline" size="sm" onClick={() => dialog.open({ kind: 'add' })}>
              <PlusIcon aria-hidden="true" />
              Add access
            </Button>
          )
        }
      >
        <DataTable
          caption={`Direct access to ${name}`}
          rows={access.bindings}
          rowKey={(binding) => `${binding.subject.kind}:${binding.subject.id}:${binding.role}`}
          empty={hiddenBindings > 0 ? null : 'No member or group has a role on this repository.'}
          columns={[
            { header: 'Member or group', primary: true, wrap: true, cell: (binding) => subject(binding.subject) },
            { header: 'Kind', muted: true, cell: (binding) => kindText[binding.subject.kind] },
            { header: 'Role', cell: (binding) => repositoryRoleLabels[binding.role] },
            ...(writable
              ? [
                  {
                    header: 'Actions',
                    type: 'actions' as const,
                    cell: (binding: BrowserRepositoryBinding) =>
                      binding.subject.kind === 'ServiceAccount' ? (
                        <span className="text-xs text-muted-foreground">Changed on the service account</span>
                      ) : (
                        <span className="inline-flex gap-1">
                          <Button
                            variant="ghost"
                            size="sm"
                            aria-label={`Change the role of ${subjectName(binding.subject)}`}
                            onClick={() => dialog.open({ kind: 'change', binding })}
                          >
                            Change role
                          </Button>
                          <Button
                            variant="ghost"
                            size="sm"
                            aria-label={`Remove ${repositoryRoleLabels[binding.role]} of ${subjectName(binding.subject)}`}
                            onClick={() => dialog.open({ kind: 'remove', binding })}
                          >
                            Remove
                          </Button>
                        </span>
                      ),
                  },
                ]
              : []),
          ]}
        />
        {hiddenBindings > 0 && (
          <p className="mt-3 text-muted-foreground">
            {hiddenBindings === 1 ? 'One more entry is' : `${hiddenBindings} more entries are`} not listed.
          </p>
        )}
      </Section>

      {panel?.kind === 'add' && <AddAccess access={access} name={name} onClose={close} />}
      {panel?.kind === 'change' && <ChangeAccess access={access} name={name} binding={panel.binding} onClose={close} />}
      {panel?.kind === 'remove' && <RemoveAccess access={access} name={name} binding={panel.binding} onClose={close} />}
    </>
  );
}

const kindOf = (subject: BrowserAccessSubject | Choice) => (subject.kind === 'Group' ? ('Group' as const) : ('User' as const));

function useChange(access: BrowserRepositoryAccess, onClose: () => void) {
  const scope = useSecurityScope();
  return useMutation({
    mutationFn: (change: { add?: BrowserRepositoryBindingChange[]; remove?: BrowserRepositoryBindingChange[] }) =>
      scope.run((signal) =>
        responseData(
          browserChangeRepositoryAccess({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { repositoryId: access.repositoryId },
            body: { ...change, expectedAccessRevision: access.accessRevision },
          }),
        ),
      ),
    onSuccess: () => {
      refreshAccess(scope);
      onClose();
    },
  });
}

/** A dialog with one access change, kept open with the reason when it is refused. */
function ChangeDialog({
  title,
  description,
  action,
  ready,
  pending,
  error,
  onSubmit,
  onClose,
  children,
}: {
  title: string;
  description: string;
  action: string;
  ready: boolean;
  pending: boolean;
  error: unknown;
  onSubmit: () => void;
  onClose: () => void;
  children: ReactNode;
}) {
  const write = useWriteAction('AdministrationWrite', useRepository().permissions);
  return (
    <SettingDialog
      title={title}
      description={description}
      wide
      action={action}
      write={write}
      ready={ready}
      pending={pending}
      error={error}
      errorTitle={changeFailed(error, 'The access was not changed')}
      onSubmit={onSubmit}
      onClose={onClose}
    >
      {children}
    </SettingDialog>
  );
}

/** A member or group with a role here is marked with it, and choosing it changes that role. */
function AddAccess({ access, name, onClose }: { access: BrowserRepositoryAccess; name: string; onClose: () => void }) {
  const subjects = useRepositoryCandidateSource(useRepository().repositoryId);
  const [picked, setPicked] = useState<Choice>();
  const [role, setRole] = useState<BrowserGroupRepositoryRole>('Reader');
  const change = useChange(access, onClose);
  const held = (id: string) => access.bindings.filter((binding) => binding.subject.id === id).map((binding) => binding.role);
  const current = picked ? held(picked.id) : [];
  return (
    <ChangeDialog
      title={`Add access to ${name}`}
      description="Give a member or a group a role on this repository. Service accounts get access on their own page."
      action="Add access"
      ready={picked !== undefined && !current.includes(role)}
      pending={change.isPending}
      error={change.error}
      onClose={onClose}
      onSubmit={() =>
        change.mutate({
          add: [{ kind: kindOf(picked!), id: picked!.id, role }],
          remove: current.map((previous) => ({ kind: kindOf(picked!), id: picked!.id, role: previous })),
        })
      }
    >
      <SingleSelect
        label="Member or group"
        source={subjects}
        value={picked}
        onChange={setPicked}
        mark={(choice) => {
          const roles = held(choice.id);
          return roles.length ? { label: `Has ${roles.map((x) => repositoryRoleLabels[x]).join(', ')}`, disabled: false } : undefined;
        }}
      />
      <RepositoryRoleField role={role} onChange={setRole} />
    </ChangeDialog>
  );
}

function ChangeAccess({
  access,
  name,
  binding,
  onClose,
}: {
  access: BrowserRepositoryAccess;
  name: string;
  binding: BrowserRepositoryBinding;
  onClose: () => void;
}) {
  const [role, setRole] = useState(binding.role);
  const change = useChange(access, onClose);
  const subject = { kind: kindOf(binding.subject), id: binding.subject.id };
  return (
    <ChangeDialog
      title={`Change the role of ${subjectName(binding.subject)}`}
      description={`On ${name}. Access from other sources stays.`}
      action="Change role"
      ready={role !== binding.role}
      pending={change.isPending}
      error={change.error}
      onClose={onClose}
      onSubmit={() => change.mutate({ remove: [{ ...subject, role: binding.role }], add: [{ ...subject, role }] })}
    >
      <RepositoryRoleField role={role} onChange={setRole} />
    </ChangeDialog>
  );
}

/** Removing a member's role says what remains of their access to this repository; removing a group's role says its members keep other sources. */
function RemoveAccess({
  access,
  name,
  binding,
  onClose,
}: {
  access: BrowserRepositoryAccess;
  name: string;
  binding: BrowserRepositoryBinding;
  onClose: () => void;
}) {
  const write = useWriteAction('AdministrationWrite', useRepository().permissions);
  const scope = useSecurityScope();
  const change = useChange(access, onClose);
  const who = subjectName(binding.subject);
  const user = binding.subject.kind === 'User';
  const explanation = useQuery({
    queryKey: [...scope.key, 'access-explanation', access.repositoryId, binding.subject.id],
    enabled: user,
    queryFn: ({ signal }) =>
      scope.run(
        (signal) =>
          responseData(
            browserExplainRepositoryAccess({
              client: scope.client,
              signal,
              path: { repositoryId: access.repositoryId, actorId: binding.subject.id },
            }),
          ),
        signal,
      ),
  });
  return (
    <ConfirmDialog
      write={write}
      title={`Remove ${repositoryRoleLabels[binding.role]} of ${who}?`}
      description={
        user ? (
          explanation.data ? (
            <p>{remainingAccess(who, binding.role, explanation.data.sources)}</p>
          ) : explanation.isError ? (
            <p>
              {who} loses this role on {name}. Access from other sources stays.
            </p>
          ) : (
            <Loading>Checking their other access…</Loading>
          )
        ) : (
          <p>
            Members of {who} lose this role on {name}. They keep access from other sources.
          </p>
        )
      }
      action="Remove"
      pendingAction="Removing…"
      destructive
      pending={change.isPending}
      error={change.error ?? undefined}
      errorTitle={changeFailed(change.error, 'The access was not removed')}
      onConfirm={() => change.mutate({ remove: [{ kind: kindOf(binding.subject), id: binding.subject.id, role: binding.role }] })}
      onClose={onClose}
    />
  );
}
