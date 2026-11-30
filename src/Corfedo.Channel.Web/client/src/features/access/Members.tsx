import { useEffect, useState } from 'react';
import { keepPreviousData, useQuery } from '@tanstack/react-query';
import { useNavigate } from '@tanstack/react-router';
import { RotateCcwIcon } from 'lucide-react';
import type { BrowserMember } from '../../api/generated';
import { BrowserError } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { useHandoff } from '../../app/handoff';
import { PageTitle } from '../../components/Primitives';
import { DataTable, RowLink, cellLine, type Column } from '../../components/corfedo/DataTable';
import { FilterBar, type ActiveFilter, type FilterDefinition } from '../../components/corfedo/FilterBar';
import { Pager, useCursorTrail } from '../../components/corfedo/Pager';
import { formatDate, formatDateTime } from '../../lib/time';
import { memberKinds, memberRoles, memberStatuses, type MemberSearch } from '../../routes/search';
import { QueryState } from '../security/parts';
import { findGroups, groupQuery } from '../groups/queries';
import { AllowRejoin } from './MemberDialogs';
import { MemberStatus } from './managed';
import { membersQuery, removedMembersQuery, tenantQuery } from './queries';
import { Button } from '@/components/ui/button';
import { cn } from '@/lib/utils';

const roleLabels: Record<keyof typeof memberRoles, string> = { administrator: 'Administrator', member: 'Member' };
const statusLabels: Record<keyof typeof memberStatuses, string> = {
  active: 'Active',
  suspended: 'Suspended',
  deactivated: 'Deactivated',
  not_provisioned: 'Not provisioned',
  account_disabled: 'Account disabled',
};
const kindLabels: Record<keyof typeof memberKinds, string> = { people: 'People', service_accounts: 'Service accounts' };
const options = (labels: Record<string, string>) => Object.entries(labels).map(([value, label]) => ({ value, label }));

/** Where the member comes from: the directory that provisions them, otherwise the connection of their last sign-in, as the groups list names it. */
const memberSource = (member: BrowserMember) =>
  member.isServiceAccount
    ? '—'
    : member.managingDirectory
      ? `Provisioned by ${member.managingDirectory.connectionName}`
      : member.signInConnectionName
        ? `Sign-in via ${member.signInConnectionName}`
        : '—';

/** The member's first two groups and the count of the others, all of them on hover. */
function GroupNames({ names }: { names: string[] }) {
  const more = names.length - 2;
  return (
    <span className="flex min-w-0 gap-1 max-md:flex-wrap" title={names.join(', ')}>
      <span className="truncate max-md:whitespace-normal">{names.slice(0, 2).join(', ')}</span>
      {more > 0 && <span className="shrink-0 text-muted-foreground">+{more}</span>}
    </span>
  );
}

/**
 * `/settings/members`: people and service accounts in name order, with the search
 * and filters in the URL and cursor paging. Rows open the member's page.
 */
export function Members({ search }: { search: MemberSearch }) {
  const scope = useSecurityScope();
  const navigate = useNavigate({ from: '/settings/members' });
  const go = (next: MemberSearch, replace = false) => void navigate({ search: (previous) => ({ ...previous, ...next }), replace });
  const result = useQuery({ ...membersQuery(scope, search), placeholderData: keepPreviousData });
  const groupsReadable = useQuery(tenantQuery(scope)).data?.permissions.includes('GroupsRead') ?? false;
  const filteredGroup = useQuery({ ...groupQuery(scope, search.group ?? ''), enabled: groupsReadable && search.group !== undefined });
  const removed = useHandoff('memberRemoved');
  const pager = useCursorTrail(search.cursor, { ...search, cursor: undefined }, (cursor) => {
    setRestarted(false);
    go({ cursor });
  });

  // A cursor the server no longer accepts (an old link) restarts from the first page.
  const [restarted, setRestarted] = useState(false);
  const rejected = result.isError && search.cursor !== undefined && result.error instanceof BrowserError && result.error.status === 400;
  useEffect(() => {
    if (rejected) {
      setRestarted(true);
      go({ cursor: undefined }, true);
    }
  }, [rejected]);

  const rows = result.data?.members;
  const seenGroups = new Map((rows ?? []).flatMap((member) => member.groups).map((group) => [group.groupId, group.name]));
  if (filteredGroup.data) seenGroups.set(filteredGroup.data.group.groupId, filteredGroup.data.group.name);
  const definitions: FilterDefinition[] = [
    { key: 'role', label: 'Workspace role', options: options(roleLabels) },
    { key: 'status', label: 'Status', options: options(statusLabels) },
    { key: 'kind', label: 'Kind', options: options(kindLabels) },
    ...(groupsReadable
      ? [
          {
            key: 'group',
            label: 'Group',
            options: [...seenGroups].map(([value, label]) => ({ value, label })),
            complete: {
              key: [...scope.key, 'members', 'group-filter'],
              load: async (text: string, signal: AbortSignal) =>
                (await findGroups(scope, text, signal)).map((group) => ({ value: group.groupId, label: group.name })),
            },
          },
        ]
      : []),
  ];
  const active: ActiveFilter[] = (['role', 'status', 'kind', 'group'] as const).flatMap((key) =>
    search[key] ? [{ key, value: search[key]! }] : [],
  );
  const applyFilters = (next: ActiveFilter[]) => {
    setRestarted(false);
    const value = <K extends 'role' | 'status' | 'kind' | 'group'>(key: K) =>
      next.find((item) => item.key === key)?.value as MemberSearch[K];
    go({ role: value('role'), status: value('status'), kind: value('kind'), group: value('group'), cursor: undefined });
  };
  const filtered = search.q !== undefined || active.length > 0;

  const columns: Column<BrowserMember>[] = [
    {
      header: 'Member',
      primary: true,
      cell: (member) => {
        const name = member.displayName || 'Unnamed account';
        const detail = member.isServiceAccount ? 'Service account' : (member.email ?? 'No email from sign-in');
        return (
          <>
            <span className={cellLine} title={name}>
              {member.isServiceAccount ? (
                <RowLink to="/settings/service-accounts/$actorId" params={{ actorId: member.actorId }} className="font-medium">
                  {name}
                </RowLink>
              ) : (
                <RowLink to="/settings/members/$actorId" params={{ actorId: member.actorId }} className="font-medium">
                  {name}
                </RowLink>
              )}
              {member.actorId === scope.session.actorId && <span className="text-muted-foreground"> · You</span>}
            </span>
            <span className={cn(cellLine, 'text-xs text-muted-foreground')} title={detail}>
              {detail}
            </span>
          </>
        );
      },
    },
    { header: 'Workspace role', width: '8.5rem', cell: (member) => member.role },
    {
      header: 'Status',
      width: '10rem',
      wrap: true,
      cell: (member) => <MemberStatus status={member.status} managing={member.managingDirectory} />,
    },
    {
      header: 'Source',
      width: '10.5rem',
      muted: true,
      cell: (member) => {
        const source = memberSource(member);
        return (
          <span className={cellLine} title={source}>
            {source}
          </span>
        );
      },
    },
    {
      header: 'Last sign-in',
      width: '12.25rem',
      type: 'date',
      cell: (member) =>
        member.lastSignInAt ? (
          <time dateTime={member.lastSignInAt} title={formatDateTime(member.lastSignInAt)}>
            {formatDate(member.lastSignInAt)}
          </time>
        ) : member.isServiceAccount ? (
          '—'
        ) : (
          'No workspace sign-in yet'
        ),
    },
    {
      header: 'Groups',
      cell: (member) =>
        member.groups.length === 0 ? (
          <span className="text-muted-foreground">None</span>
        ) : (
          <GroupNames names={member.groups.map((group) => group.name)} />
        ),
    },
  ];
  return (
    <>
      <PageTitle title="Members">
        People and service accounts in this workspace. People become members when a sign-in connection admits them or an identity provider
        provisions them.
      </PageTitle>
      {removed && (
        <p role="status" className="mb-4 text-muted-foreground">
          {removed}
        </p>
      )}
      {restarted && (
        <p role="status" className="mb-3 flex items-center gap-2 text-muted-foreground">
          <RotateCcwIcon className="size-4 shrink-0" aria-hidden="true" />
          This link pointed to a page that no longer exists. Showing the first page.
        </p>
      )}
      <DataTable
        caption="Workspace members"
        columns={columns}
        rows={rows}
        rowKey={(member) => member.actorId}
        pending={<QueryState query={result} loading="Loading members…" />}
        empty={
          filtered ? (
            <>
              No members match these filters.{' '}
              <button
                type="button"
                className="font-medium link"
                onClick={() => {
                  setRestarted(false);
                  go({ q: undefined, role: undefined, status: undefined, kind: undefined, group: undefined, cursor: undefined });
                }}
              >
                Clear filters
              </button>
            </>
          ) : (
            'No members yet.'
          )
        }
        toolbar={
          <FilterBar
            label="Search and filter members"
            definitions={definitions}
            filters={active}
            onFiltersChange={applyFilters}
            text={search.q}
            onText={(q) => {
              setRestarted(false);
              go({ q, cursor: undefined });
            }}
            placeholder="Search by name or email"
          />
        }
        footer={
          rows && (
            <Pager
              next={result.data?.nextCursor ? () => pager.next(result.data!.nextCursor!) : undefined}
              previous={pager.previous}
              first={pager.first}
            />
          )
        }
      />
      <RemovedMembers />
    </>
  );
}

/** Removed members kept out by their suspension, listed only when there are any. */
function RemovedMembers() {
  const scope = useSecurityScope();
  const result = useQuery(removedMembersQuery(scope));
  const [allowing, setAllowing] = useState<BrowserMember>();
  const rows = result.data?.members;
  if (!rows?.length) return null;
  const columns: Column<BrowserMember>[] = [
    {
      header: 'Person',
      primary: true,
      cell: (member) => (
        <>
          <span className={cn(cellLine, 'font-medium')} title={member.displayName || 'Unnamed account'}>
            {member.displayName || 'Unnamed account'}
          </span>
          <span className={cn(cellLine, 'text-xs text-muted-foreground')} title={member.email ?? undefined}>
            {member.email ?? 'No email from sign-in'}
          </span>
        </>
      ),
    },
    {
      header: 'Removed',
      type: 'date',
      cell: (member) =>
        member.removedAt ? (
          <time dateTime={member.removedAt} title={formatDateTime(member.removedAt)}>
            {formatDate(member.removedAt)}
          </time>
        ) : (
          '—'
        ),
    },
    {
      header: 'Action',
      cell: (member) => (
        <Button variant="outline" size="sm" onClick={() => setAllowing(member)}>
          Allow to rejoin
        </Button>
      ),
    },
  ];
  return (
    <section className="mt-8" aria-labelledby="removed-members">
      <h2 id="removed-members" className="mb-1 text-base font-semibold">
        Removed and kept out
      </h2>
      <p className="mb-3 text-muted-foreground">These people were removed and are kept out. Signing in does not make them members again.</p>
      <DataTable
        caption="Removed members kept out"
        columns={columns}
        rows={rows}
        rowKey={(member) => member.actorId}
        empty="No removed members are kept out."
      />
      {allowing && result.data && (
        <AllowRejoin member={allowing} revision={result.data.accessRevision} onClose={() => setAllowing(undefined)} />
      )}
    </section>
  );
}
