import { useState, type FormEvent, type ReactNode } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Link, useNavigate } from '@tanstack/react-router';
import type { BrowserGroup, BrowserGroupRepositoryRole } from '../../api/generated';
import { useSecurityScope } from '../../app/context';
import { useWriteAction } from '../../app/writeAction';
import { Failure, Loading, PageTitle } from '../../components/Primitives';
import { WriteButton } from '../../components/corfedo/WriteButton';
import { RepositoryRoleField } from '../access/CompareRoles';
import { repositoryRoleLabels } from '../access/roles';
import { BulkSelect, type Choice, useMemberSource, useRepositorySource } from '../access/Selection';
import { changeMembers, changeRepositories, counted } from './GroupPage';
import { refreshGroups, groupQuery } from './queries';
import { Button } from '@/components/ui/button';

/*
 * Selection pages that add several members or repositories to a group in one change.
 * Saving returns to the group's page, which states the result once.
 */

function WithGroup({ groupId, title, children }: { groupId: string; title: string; children: (entry: BrowserGroup) => ReactNode }) {
  const query = useQuery(groupQuery(useSecurityScope(), groupId));
  const trail = (
    <Link to="/settings/groups/$groupId" params={{ groupId }} className="hover:underline">
      {query.data?.group.name ?? 'Group'}
    </Link>
  );
  if (query.isPending)
    return (
      <>
        <PageTitle title={title} trail={trail} />
        <Loading>Loading group…</Loading>
      </>
    );
  if (query.isError)
    return (
      <>
        <PageTitle title={title} trail={trail} />
        <Failure error={query.error} retry={() => void query.refetch()} />
      </>
    );
  return (
    <>
      <PageTitle title={`${title} to ${query.data.group.name}`} page={`${title} · ${query.data.group.name}`} trail={trail} />
      {children(query.data)}
    </>
  );
}

/** Saves one change and returns to the group's page with its result; a failure stays on the page with the reason. */
function useSaveAndReturn(entry: BrowserGroup, run: () => Promise<unknown>, result: () => string) {
  const scope = useSecurityScope();
  const navigate = useNavigate();
  return useMutation({
    mutationFn: run,
    onSuccess: async () => {
      await navigate({ to: '/settings/groups/$groupId', params: { groupId: entry.group.groupId }, state: { groupChanged: result() } });
      refreshGroups(scope);
    },
  });
}

function Actions({ entry, action, ready, pending }: { entry: BrowserGroup; action: string; ready: boolean; pending: boolean }) {
  const write = useWriteAction('GroupsWrite');
  return (
    <div className="flex flex-wrap gap-2">
      <WriteButton action={write} type="submit" disabled={!ready || pending}>
        {pending ? 'Saving…' : action}
      </WriteButton>
      <Button asChild variant="outline">
        <Link to="/settings/groups/$groupId" params={{ groupId: entry.group.groupId }}>
          Cancel
        </Link>
      </Button>
    </div>
  );
}

export function AddGroupMembersPage({ groupId }: { groupId: string }) {
  return (
    <WithGroup groupId={groupId} title="Add members">
      {(entry) => <AddMembers entry={entry} />}
    </WithGroup>
  );
}

function AddMembers({ entry }: { entry: BrowserGroup }) {
  const scope = useSecurityScope();
  const members = useMemberSource();
  const [chosen, setChosen] = useState<Choice[]>([]);
  const save = useSaveAndReturn(
    entry,
    () => changeMembers(scope, entry, { add: chosen.map((choice) => choice.id) }),
    () => `Added ${counted(chosen.length, 'member')}.`,
  );
  const submit = (event: FormEvent) => {
    event.preventDefault();
    if (chosen.length) save.mutate();
  };
  return (
    <form noValidate onSubmit={submit} className="grid max-w-5xl gap-6">
      <BulkSelect
        label="People and service accounts"
        source={members}
        value={chosen}
        onChange={setChosen}
        mark={(choice) => (choice.groups?.includes(entry.group.groupId) ? { label: 'Already a member', disabled: true } : undefined)}
      />
      {save.isError && <Failure className="my-0" error={save.error} title="The members were not added" />}
      <Actions
        entry={entry}
        ready={chosen.length > 0}
        pending={save.isPending}
        action={chosen.length ? `Add ${counted(chosen.length, 'member')}` : 'Add members'}
      />
    </form>
  );
}

export function AddGroupRepositoriesPage({ groupId }: { groupId: string }) {
  return (
    <WithGroup groupId={groupId} title="Add repositories">
      {(entry) => <AddRepositories entry={entry} />}
    </WithGroup>
  );
}

/**
 * One role for every chosen repository. A repository where the group already has that role cannot be chosen; one where it has another
 * role is marked with it, and choosing it changes the role.
 */
function AddRepositories({ entry }: { entry: BrowserGroup }) {
  const scope = useSecurityScope();
  const repositories = useRepositorySource();
  const [role, setRole] = useState<BrowserGroupRepositoryRole>('Reader');
  const [chosen, setChosen] = useState<Choice[]>([]);
  const held = new Map<string, BrowserGroupRepositoryRole[]>();
  for (const binding of entry.repositoryBindings) held.set(binding.repositoryId, [...(held.get(binding.repositoryId) ?? []), binding.role]);
  const changing = chosen.filter((choice) => !held.get(choice.id)?.includes(role));
  const label = repositoryRoleLabels[role];
  const save = useSaveAndReturn(
    entry,
    () =>
      changeRepositories(scope, entry, {
        add: changing.map((choice) => ({ repositoryId: choice.id, role })),
        remove: changing.flatMap((choice) => (held.get(choice.id) ?? []).map((previous) => ({ repositoryId: choice.id, role: previous }))),
      }),
    () => `Gave ${label} on ${counted(changing.length, 'repository', 'repositories')}.`,
  );
  const submit = (event: FormEvent) => {
    event.preventDefault();
    if (changing.length) save.mutate();
  };
  return (
    <form noValidate onSubmit={submit} className="grid max-w-5xl gap-6">
      <RepositoryRoleField
        role={role}
        onChange={(next) => {
          setRole(next);
          setChosen((current) => current.filter((choice) => !held.get(choice.id)?.includes(next)));
        }}
      />
      <BulkSelect
        label="Repositories"
        source={repositories}
        value={chosen}
        onChange={setChosen}
        mark={(choice) => {
          const roles = held.get(choice.id);
          return roles
            ? { label: `Has ${roles.map((x) => repositoryRoleLabels[x]).join(', ')}`, disabled: roles.includes(role) }
            : undefined;
        }}
      />
      {save.isError && <Failure className="my-0" error={save.error} title="The repository access was not changed" />}
      <Actions
        entry={entry}
        ready={changing.length > 0}
        pending={save.isPending}
        action={changing.length ? `Give ${label} on ${counted(changing.length, 'repository', 'repositories')}` : `Give ${label}`}
      />
    </form>
  );
}
