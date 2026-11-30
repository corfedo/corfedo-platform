import { useMutation } from '@tanstack/react-query';
import {
  browserAllowMemberRejoin,
  browserChangeMember,
  browserRemoveMember,
  type BrowserMember,
  type BrowserMemberRole,
  type BrowserMemberState,
} from '../../api/generated';
import { responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import type { SecurityScope } from '../../app/security';
import { useWriteAction } from '../../app/writeAction';
import { ConfirmDialog } from '../../components/corfedo/ConfirmDialog';
import { suspendedHere } from './managed';

/** Refreshes every access read after a membership change; the scope may have been left meanwhile. */
export function refreshAccess(scope: SecurityScope) {
  if (!scope.signal.aborted) void scope.queries.invalidateQueries({ queryKey: scope.key });
}

/** Changes a member's role or state, keeping the other. */
function useChangeMember(member: BrowserMember, revision: string, onClose: () => void) {
  const scope = useSecurityScope();
  return useMutation({
    mutationFn: (change: { role: BrowserMemberRole; state: BrowserMemberState }) =>
      scope.run((signal) =>
        responseData(
          browserChangeMember({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { actorId: member.actorId },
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

/** Make administrator or Make member. The server keeps an active administrator who can sign in, so demoting oneself needs another one. */
export function ChangeRole({ member, revision, onClose }: { member: BrowserMember; revision: string; onClose: () => void }) {
  const scope = useSecurityScope();
  const change = useChangeMember(member, revision, onClose);
  const write = useWriteAction('MembersWrite');
  const promote = member.role !== 'Administrator';
  const self = member.actorId === scope.session.actorId;
  return (
    <ConfirmDialog
      write={write}
      title={promote ? `Make ${member.displayName} an administrator?` : `Make ${member.displayName} a member?`}
      description={
        promote ? (
          <p>
            Administrators have every permission in this workspace: they manage members, groups, sign-in, sources and settings, and have
            every repository permission.
          </p>
        ) : (
          <>
            <p>
              {self ? 'You lose' : 'They lose'} administrator permissions and keep the access {self ? 'your' : 'their'} groups, direct
              repository access and the default repository role give.
            </p>
            {self && <p>Another active administrator who can sign in must remain.</p>}
          </>
        )
      }
      action={promote ? 'Make administrator' : 'Make member'}
      pendingAction="Saving…"
      destructive={!promote}
      pending={change.isPending}
      error={change.error ?? undefined}
      errorTitle="The role was not changed"
      onConfirm={() =>
        change.mutate({ role: promote ? 'Administrator' : 'Member', state: suspendedHere(member.status) ? 'Suspended' : 'Active' })
      }
      onClose={onClose}
    />
  );
}

/** Suspend or Restore, keeping the member's groups, permissions and repository access. Suspension ends their API keys, clients and sessions. */
export function ChangeState({ member, revision, onClose }: { member: BrowserMember; revision: string; onClose: () => void }) {
  const scope = useSecurityScope();
  const change = useChangeMember(member, revision, onClose);
  const write = useWriteAction('MembersWrite');
  const suspend = !suspendedHere(member.status);
  const self = member.actorId === scope.session.actorId;
  const managed = member.managingDirectory != null;
  const name = member.displayName;
  return (
    <ConfirmDialog
      write={write}
      title={
        managed
          ? suspend
            ? `Suspend ${name} in Corfedo?`
            : `Restore ${name} in Corfedo?`
          : suspend
            ? `Suspend ${name}?`
            : `Restore ${name}?`
      }
      description={
        suspend ? (
          <>
            <p>
              They cannot use this workspace, and signing in again does not restore access. Their API keys and signed-in clients are revoked
              and their sessions on this workspace end.
            </p>
            <p>Their groups, workspace permissions and repository access are kept for when you restore them.</p>
            {managed && <p>The identity provider keeping them active does not restore them.</p>}
            {self && <p>You lose access to this workspace at once, and another administrator must restore you.</p>}
          </>
        ) : (
          <>
            <p>
              They regain access with the groups, workspace permissions and repository access they had. They sign in again and create new
              API keys.
            </p>
            {(member.status.includes('DirectoryDeactivated') || member.status.includes('NotProvisioned')) && (
              <p>The identity provider still keeps them out until it activates or provisions them.</p>
            )}
          </>
        )
      }
      action={managed ? (suspend ? 'Suspend in Corfedo' : 'Restore in Corfedo') : suspend ? 'Suspend' : 'Restore'}
      pendingAction="Saving…"
      destructive={suspend}
      pending={change.isPending}
      error={change.error ?? undefined}
      errorTitle={suspend ? 'The member was not suspended' : 'The member was not restored'}
      onConfirm={() => change.mutate({ role: member.role, state: suspend ? 'Suspended' : 'Active' })}
      onClose={onClose}
    />
  );
}

/**
 * Removal is a soft delete that offboards the member from this workspace. The text states what it removes and what it cannot prevent.
 * `onRemoved` runs before the reads are refreshed, so the page of the removed member can leave first.
 */
export function RemoveMember({
  member,
  revision,
  onClose,
  onRemoved,
}: {
  member: BrowserMember;
  revision: string;
  onClose: () => void;
  onRemoved: () => Promise<unknown>;
}) {
  const scope = useSecurityScope();
  const write = useWriteAction('MembersWrite');
  const remove = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserRemoveMember({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { actorId: member.actorId },
            body: { expectedAccessRevision: revision },
          }),
        ),
      ),
    onSuccess: async () => {
      await onRemoved();
      refreshAccess(scope);
    },
  });
  return (
    <ConfirmDialog
      write={write}
      title={`Remove ${member.displayName} from this workspace?`}
      description={
        <>
          <p>
            Their group memberships, workspace permissions and repository access here are deleted, their API keys and signed-in clients are
            revoked and their sessions on this workspace end. Their conversations and search history stay.
          </p>
          {suspendedHere(member.status) ? (
            <p>They stay suspended, so signing in again does not make them a member until you allow them to rejoin.</p>
          ) : (
            <p>
              If their sign-in still meets the admission conditions, signing in again makes them a new member with only the default
              repository role. To keep them out, suspend them first, or remove them at the identity provider.
            </p>
          )}
        </>
      }
      action="Remove"
      pendingAction="Removing…"
      destructive
      pending={remove.isPending}
      error={remove.error ?? undefined}
      errorTitle="The member was not removed"
      onConfirm={() => remove.mutate()}
      onClose={onClose}
    />
  );
}

/** Clears the suspension of a removed member. They stay removed until a sign-in admits them under the connection's conditions. */
export function AllowRejoin({ member, revision, onClose }: { member: BrowserMember; revision: string; onClose: () => void }) {
  const scope = useSecurityScope();
  const write = useWriteAction('MembersWrite');
  const allow = useMutation({
    mutationFn: () =>
      scope.run((signal) =>
        responseData(
          browserAllowMemberRejoin({
            client: scope.client,
            signal,
            headers: scope.headers,
            path: { actorId: member.actorId },
            body: { expectedAccessRevision: revision },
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
      title={`Allow ${member.displayName} to rejoin?`}
      description={
        <p>
          Their next sign-in makes them a member again if it meets the admission conditions. They start with only the default repository
          role.
        </p>
      }
      action="Allow to rejoin"
      pendingAction="Saving…"
      pending={allow.isPending}
      error={allow.error ?? undefined}
      errorTitle="Rejoining was not allowed"
      onConfirm={() => allow.mutate()}
      onClose={onClose}
    />
  );
}
