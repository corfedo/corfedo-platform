import { useQuery } from '@tanstack/react-query';
import { useSecurityScope } from './context';
import type { WritePolicy } from './security';
import { tenantQuery } from '../features/access/queries';

/**
 * Whether a final write action (Create, Save, Delete, Connect, Install, Dismiss, Reopen) can be taken. A `reason` says why it cannot,
 * and a page shows such an action disabled with it; an action disabled without a reason is one the actor may not take, which pages
 * leave out. The backend authorizes every write itself.
 */
export type WriteAction = { disabled: boolean; reason?: string };

/**
 * The write action of a scope with the `writes` policy for `permission`, given the actor's granted permissions; without a permission the
 * page offers the action to everyone who sees it. A scope that refuses writes disables every action with its reason.
 */
export function writeAction(writes: WritePolicy, granted: readonly string[] | undefined, permission?: string): WriteAction {
  if (!writes.allowed) return { disabled: true, reason: writes.reason };
  return { disabled: permission !== undefined && !(granted?.includes(permission) ?? false) };
}

/**
 * The write action for a permission of the scope's workspace, or for a permission of `granted` when the object carries its own (a
 * repository's permissions).
 */
export function useWriteAction(permission?: string, granted?: readonly string[]): WriteAction {
  const scope = useSecurityScope();
  const workspace = useQuery({ ...tenantQuery(scope), enabled: permission !== undefined && !granted && scope.writes.allowed }).data
    ?.permissions;
  return writeAction(scope.writes, granted ?? workspace, permission);
}

/** Whether a page offers the action: it can be taken, or it is shown disabled with its reason. */
export function offered(action: WriteAction) {
  return !action.disabled || action.reason !== undefined;
}
