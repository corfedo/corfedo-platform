import type {
  BrowserGroupData,
  BrowserGroupMember,
  BrowserGroupMembersData,
  BrowserGroupMembersResponses,
  BrowserGroupRepositoryBinding,
  BrowserGroupRepositoryRole,
  BrowserGroupResponses,
  BrowserGroupsData,
  BrowserGroupsResponses,
  BrowserGroupSummary,
  BrowserGroupTenantRole,
} from '../../api/generated';
import { get, paged, type ExampleRoute } from '../example/client';
import { exampleId, matching } from './example';
import { people, type Team } from './people';
import * as repositories from './repositories';
import type { ExampleRepository } from './repositories';
import { directoryGroupIds, managedPerson, offer, offeredGroupId, oktaDirectory, personStatus } from './provisioning';
import { exampleServiceAccounts, serviceAccountStatus } from './serviceAccounts';
import { okta } from './signin';

/**
 * A group of the example workspace: its summary, the team whose people are its members, its repository roles and, for a group whose members
 * come from Okta sign-in, its claim values. Okta's directory provisions the groups of `directoryGroupIds`.
 */
type ExampleGroup = {
  summary: BrowserGroupSummary;
  team?: Team;
  members?: string[];
  bindings: [ExampleRepository[], BrowserGroupRepositoryRole][];
  claimValues?: string[];
};

/** The engineering groups take their members from Okta's groups claim. */
const oktaGroups: Record<number, string[]> = {
  6: ['eng-platform'],
  7: ['eng-payments'],
  8: ['eng-android', 'eng-ios'],
  9: ['eng-data'],
  10: ['engineering'],
};

function group(
  n: number,
  name: string,
  memberCount: number,
  description: string | null,
  tenantRoles: BrowserGroupTenantRole[] = [],
  bindings: [ExampleRepository[], BrowserGroupRepositoryRole][] = [],
  team?: Team,
  members?: string[],
): ExampleGroup {
  const repositoryCount = bindings.reduce((count, [rows]) => count + rows.length, 0);
  const claimValues = oktaGroups[n];
  const groupId = exampleId('a0c0ab00', n);
  const source = claimValues
    ? { source: 'SignInClaims' as const, sourceConnectionId: okta, sourceConnectionName: 'Okta' }
    : directoryGroupIds.has(groupId)
      ? { source: 'Directory' as const, sourceDirectory: oktaDirectory }
      : { source: 'Manual' as const };
  return {
    summary: { groupId, name, memberCount, revision: '7', description, tenantRoles, repositoryCount, ...source },
    team,
    members,
    bindings,
    claimValues,
  };
}

/** The team's people whom Okta's directory provisions: the members of a group the directory provisions. */
const provisioned = (team: Team) =>
  people.filter((person) => person.team === team && managedPerson(person)).map((person) => person.actorId);

/** The workspace's 40 groups: teams with repository roles on their services, administration groups and guilds. */
export function exampleGroups(): ExampleGroup[] {
  const { payments, mobile, platform, data } = repositories;
  return [
    group(
      1,
      'Workspace administrators',
      4,
      'Manage members, groups, sign-in and repository settings.',
      ['AccessManager', 'RepositoryAdministrator'],
      [],
      undefined,
      [people[0]!.actorId, people[1]!.actorId, people[2]!.actorId, people[12]!.actorId],
    ),
    group(2, 'Security', 31, 'Product security and incident response.', ['SecurityManager', 'RepositoryReader'], [], 'Security'),
    group(3, 'Auditors', 6, 'Internal audit and compliance reviews.', ['AuditReader'], [], undefined, [
      people[2]!.actorId,
      people[10]!.actorId,
    ]),
    group(4, 'AI administrators', 3, 'Own AI providers, profiles and spending limits.', ['AiAdministrator'], [], undefined, [
      people[0]!.actorId,
      people[11]!.actorId,
      people[12]!.actorId,
    ]),
    group(5, 'Integration administrators', 2, 'Install and configure the Slack app.', ['IntegrationAdministrator'], [], undefined, [
      people[12]!.actorId,
      people[7]!.actorId,
    ]),
    group(6, 'Platform', 214, 'Infrastructure, developer experience and reliability.', [], [[platform, 'Maintainer']], 'Platform'),
    group(7, 'Payments', 186, 'Checkout, ledger and payouts services.', [], [[payments, 'Maintainer']], 'Payments'),
    group(8, 'Mobile', 142, 'Android and iOS apps.', [], [[mobile, 'Maintainer']], 'Mobile'),
    group(9, 'Data', 118, 'Pipelines, analytics and machine learning.', [], [[data, 'Maintainer']], 'Data'),
    group(
      10,
      'Engineering',
      1268,
      'Every engineer. Read access to all code.',
      ['RepositoryReader'],
      [],
      undefined,
      people.map((x) => x.actorId),
    ),
    group(
      11,
      'Payments · Checkout',
      64,
      'Checkout API and payment pages.',
      [],
      [[[repositories.axum, repositories.tower, repositories.express], 'Admin']],
      'Payments',
    ),
    group(
      12,
      'Payments · Ledger',
      41,
      'Double-entry ledger and reconciliation.',
      [],
      [[[repositories.tokio, repositories.tracing], 'Admin']],
      'Payments',
    ),
    group(
      13,
      'Payments · Fraud',
      27,
      'Risk scoring and dispute handling.',
      [],
      [[[repositories.fastapi, repositories.starlette], 'Admin']],
      'Payments',
    ),
    group(
      14,
      'Mobile · Android',
      78,
      null,
      [],
      [[[repositories.nowInAndroid, repositories.okhttp, repositories.leakcanary], 'Admin']],
      'Mobile',
    ),
    group(15, 'Mobile · iOS', 52, null, [], [], 'Mobile'),
    group(16, 'Data · Pipelines', 46, 'Batch and streaming pipelines.', [], [[[repositories.delta], 'Admin']], 'Data'),
    group(
      17,
      'Data · Machine learning',
      33,
      'Ranking and recommendation models.',
      [],
      [[[repositories.scikitLearn, repositories.faiss], 'Admin']],
      'Data',
    ),
    group(18, 'Site reliability', 38, 'On-call for production services.', [], [[platform, 'Triage']], undefined, provisioned('Platform')),
    group(
      19,
      'Developer experience',
      22,
      'Build tooling, CI and internal developer portal.',
      [],
      [[[repositories.vite], 'Maintainer']],
      'Platform',
    ),
    group(
      20,
      'Application security',
      12,
      'Code review and dependency risk.',
      [],
      [[[...payments, ...mobile], 'SecurityReader']],
      'Security',
    ),
    group(21, 'Incident response', 18, 'Paged for security incidents.', [], [], undefined, provisioned('Security')),
    group(22, 'Release managers', 9, 'Approve production releases.', [], [[[repositories.axum, repositories.nowInAndroid], 'Maintainer']]),
    group(23, 'Architecture guild', 26, 'Cross-team design reviews.', []),
    group(24, 'Frontend guild', 57, null, []),
    group(25, 'API reviewers', 14, 'Review public API changes.', [], [[[repositories.axum, repositories.fastapi], 'Triage']]),
    group(
      26,
      'Observability',
      17,
      'Metrics, logs and tracing.',
      [],
      [[[repositories.prometheus, repositories.tracing], 'Maintainer']],
      'Platform',
    ),
    group(
      27,
      'Infrastructure',
      44,
      'Clusters, networking and provisioning.',
      [],
      [[[repositories.opentofu, repositories.helm, repositories.kustomize], 'Admin']],
      'Platform',
    ),
    group(28, 'Identity', 15, 'Sign-in and account services.', [], [[[repositories.aspnetcore], 'Maintainer']]),
    group(29, 'Notifications', 11, null, [], [[[repositories.ktor], 'Maintainer']]),
    group(30, 'Search', 13, 'Product search and indexing.', [], [[[repositories.faiss], 'Maintainer']]),
    group(31, 'Growth', 24, null, []),
    group(
      32,
      'Partner integrations',
      16,
      'Payment networks and banking partners.',
      [],
      [[[repositories.reqwest, repositories.httpx, repositories.axios], 'Maintainer']],
    ),
    group(33, 'Support engineering', 21, 'Read access for customer escalations.', ['RepositoryReader']),
    group(34, 'Quality engineering', 19, null, []),
    group(35, 'Design systems', 12, 'Shared web and mobile components.', [], [[[repositories.composeSamples], 'Maintainer']]),
    group(36, 'Open source office', 5, 'Review outbound contributions.', [], []),
    group(37, 'Compliance', 7, 'PCI DSS and SOC 2 evidence.', ['AuditReader']),
    group(
      38,
      'Contractors',
      34,
      'External contributors with access to listed repositories only.',
      [],
      [[[repositories.composeSamples, repositories.retrofit], 'Reader']],
    ),
    group(39, 'Interns 2026', 23, null, [], [[[repositories.express, repositories.fastapi], 'Reader']]),
    group(
      40,
      'Automation',
      3,
      'Service accounts that index and release code.',
      [],
      [[[...payments, ...platform], 'Reader']],
      undefined,
      exampleServiceAccounts()
        .slice(0, 3)
        .map((account) => account.actorId),
    ),
  ];
}

function bindingsOf(entry: ExampleGroup): BrowserGroupRepositoryBinding[] {
  return entry.bindings.flatMap(([rows, role]) => rows.map((repository) => ({ ...repository, role })));
}

/** The group's members with the status the Members page shows for them. */
function membersOf(entry: ExampleGroup): BrowserGroupMember[] {
  const accounts = exampleServiceAccounts()
    .filter((account) => entry.members?.includes(account.actorId))
    .map((account) => ({
      actorId: account.actorId,
      kind: 'ServiceAccount' as const,
      name: account.name,
      status: serviceAccountStatus(account),
    }));
  return [
    ...people
      .filter((person) => (entry.members ? entry.members.includes(person.actorId) : person.team === entry.team))
      .map((person) => ({ actorId: person.actorId, kind: 'User' as const, name: person.name, status: personStatus(person) })),
    ...accounts,
  ];
}

/** The example group with `groupId`; an unknown ID reads as a missing group. */
function find(groupId: string) {
  const entry = exampleGroups().find((x) => x.summary.groupId === groupId);
  if (!entry) throw new Error('This group does not exist in the example workspace.');
  return entry;
}

export const groupRoutes = (): ExampleRoute[] => [
  get<BrowserGroupsData, BrowserGroupsResponses>('/web-api/groups', ({ query }) => {
    const page = paged(
      matching(
        exampleGroups().map((x) => x.summary),
        query.text('q'),
        (x) => x.name,
      ),
      query,
    );
    return { groups: page.rows, nextCursor: page.nextCursor };
  }),
  get<BrowserGroupData, BrowserGroupResponses>('/web-api/groups/{groupId}', ({ path }) => {
    const entry = find(path.groupId);
    return {
      group: entry.summary,
      tenantRoles: entry.summary.tenantRoles,
      repositoryBindings: bindingsOf(entry),
      hiddenRepositoryBindingCount: 0,
      accessRevision: '42',
      claimValues: entry.claimValues ?? [],
      handover: entry.summary.groupId === offeredGroupId ? offer : null,
    };
  }),
  get<BrowserGroupMembersData, BrowserGroupMembersResponses>('/web-api/groups/{groupId}/members', ({ path, query }) => {
    const page = paged(
      matching(membersOf(find(path.groupId)), query.text('q'), (x) => x.name ?? ''),
      query,
      100,
    );
    return { members: page.rows, nextCursor: page.nextCursor };
  }),
];
