import type {
  BrowserAccessSource,
  BrowserApiKeyPolicyData,
  BrowserApiKeyPolicyResponses,
  BrowserClientConnection,
  BrowserClientConnectionsData,
  BrowserClientConnectionsResponses,
  BrowserDirectoryData,
  BrowserDirectoryEntry,
  BrowserDirectoryResponses,
  BrowserMember,
  BrowserMemberData,
  BrowserMemberRepositoryAccess,
  BrowserMemberRepositoryAccessData,
  BrowserMemberRepositoryAccessResponses,
  BrowserMemberResponses,
  BrowserMembersData,
  BrowserMembersResponses,
  BrowserRepositoryCandidatesData,
  BrowserRepositoryCandidatesResponses,
  BrowserRepositoryChoicesData,
  BrowserRepositoryChoicesResponses,
  BrowserTenantData,
  BrowserTenantResponses,
} from '../../api/generated';
import { get, paged, type ExampleRoute } from '../example/client';
import { ago, company, days, exampleId, hours, matching } from './example';
import { exampleGroups } from './groups';
import { aiko, chloe, daniel, isabela, lukas, maya, noah, people, priya, rahul, sofia, wei, type Person } from './people';
import { managedPerson, oktaDirectory, personStatus } from './provisioning';
import * as repositories from './repositories';
import { exampleKeys, exampleServiceAccounts, serviceAccounts, serviceAccountStatus } from './serviceAccounts';

/** Every workspace permission: the example workspace is shown as its administrators see it; the example scope makes it read-only. */
const permissions = [
  'MembersRead',
  'MembersWrite',
  'GroupsRead',
  'GroupsWrite',
  'SignInRead',
  'SignInWrite',
  'SettingsRead',
  'SettingsWrite',
  'SourcesRead',
  'SourcesWrite',
  'ClientApplicationsRead',
  'ClientApplicationsWrite',
  'ServiceAccountsRead',
  'ServiceAccountsWrite',
  'IntegrationsRead',
  'IntegrationsWrite',
  'AiInvoke',
  'AiManage',
  'AuditRead',
  'UsageRead',
  'SearchHistoryRead',
  'SearchHistoryWrite',
  'SavedContextsRead',
  'SavedContextsWrite',
  'ConversationsRead',
  'ConversationsWrite',
  'SearchDiagnosticsRead',
  'AgentTracesRead',
  'WorkspaceContextsWrite',
  'DirectoryRead',
];
export const repositoryPermissions = [
  'CodeRead',
  'DependenciesRead',
  'SecurityRead',
  'SecurityWrite',
  'IndexingRead',
  'IndexingWrite',
  'AdministrationRead',
  'AdministrationWrite',
];

/** The example workspace, which the example scope selects. */
export const exampleWorkspace = { tenantId: exampleId('a0c0a0a0', 1), name: company.name, origin: `https://corfedo.${company.domain}` };

const administrators = new Set([maya, daniel, priya, sofia].map((x) => x.actorId));
const github = new Set([chloe, wei, isabela].map((x) => x.actorId));
const signedIn: Record<string, number> = { [maya.actorId]: 25, [daniel.actorId]: 3 * hours, [priya.actorId]: 50 };

function groupsOf(actorId: string, team?: string) {
  return exampleGroups()
    .filter((entry) => (entry.members ? entry.members.includes(actorId) : entry.team !== undefined && entry.team === team))
    .map((entry) => ({ groupId: entry.summary.groupId, name: entry.summary.name, source: entry.summary.source }));
}

function personMember(person: Person, index: number): BrowserMember {
  const suspended = person.actorId === noah.actorId;
  return {
    actorId: person.actorId,
    displayName: person.name,
    isServiceAccount: false,
    status: personStatus(person),
    role: administrators.has(person.actorId) ? 'Administrator' : 'Member',
    personalApiKeys: 'Inherit',
    email: person.email,
    signInConnectionName: github.has(person.actorId) ? 'GitHub' : 'Okta',
    lastSignInAt: ago(suspended ? 41 * days : (signedIn[person.actorId] ?? (index * 7 + 2) * hours)),
    groups: groupsOf(person.actorId, person.team),
    managingDirectory: managedPerson(person) ? oktaDirectory : null,
  };
}

export function exampleMembers(): BrowserMember[] {
  const accounts = exampleServiceAccounts().map((account): BrowserMember => ({
    actorId: account.actorId,
    displayName: account.name,
    isServiceAccount: true,
    status: serviceAccountStatus(account),
    role: 'Member',
    personalApiKeys: 'Inherit',
    groups: groupsOf(account.actorId),
  }));
  return [...people.map(personMember), ...accounts].toSorted((a, b) => a.displayName.localeCompare(b.displayName));
}

function findMember(actorId: string) {
  const member = exampleMembers().find((x) => x.actorId === actorId);
  if (!member) throw new Error('This member does not exist in the example workspace.');
  return member;
}

/** Direct repository roles: people who maintain one service outside their team's group. */
const direct: Record<string, [repositories.ExampleRepository, 'Admin' | 'Maintainer' | 'Triage'][]> = {
  [lukas.actorId]: [[repositories.tracing, 'Maintainer']],
  [aiko.actorId]: [[repositories.ktor, 'Triage']],
  [rahul.actorId]: [[repositories.fastapi, 'Maintainer']],
};

/** A member's access to every repository, then to single repositories by the search text. */
function memberRepositoryAccess(actorId: string, q: string | undefined) {
  const member = findMember(actorId);
  const held = exampleGroups().filter((entry) => member.groups.some((group) => group.groupId === entry.summary.groupId));
  const everywhere: BrowserAccessSource[] =
    member.role === 'Administrator'
      ? [{ kind: 'Administrator', repositoryRole: 'Admin' }]
      : held.flatMap((entry) =>
          entry.summary.tenantRoles.flatMap((role): BrowserAccessSource[] =>
            role === 'RepositoryReader' || role === 'SecurityManager'
              ? [
                  {
                    kind: 'GroupTenantRole',
                    tenantRole: role,
                    group: { kind: 'Group', id: entry.summary.groupId, name: entry.summary.name },
                  },
                ]
              : [],
          ),
        );
  const rows = new Map<string, BrowserMemberRepositoryAccess>();
  const add = (repository: repositories.ExampleRepository, source: BrowserAccessSource) => {
    const row = rows.get(repository.repositoryId) ?? { ...repository, sources: [] };
    row.sources.push(source);
    rows.set(repository.repositoryId, row);
  };
  for (const entry of held)
    for (const [list, role] of entry.bindings)
      for (const repository of list)
        add(repository, {
          kind: 'Group',
          repositoryRole: role,
          group: { kind: 'Group', id: entry.summary.groupId, name: entry.summary.name },
        });
  for (const [repository, role] of direct[actorId] ?? []) add(repository, { kind: 'Direct', repositoryRole: role });
  const account = exampleServiceAccounts().find((x) => x.actorId === actorId);
  for (const id of account?.repositoryReaderIds ?? []) {
    const repository = Object.values(repositories).find(
      (x): x is repositories.ExampleRepository => !Array.isArray(x) && x.repositoryId === id,
    );
    if (repository) add(repository, { kind: 'Direct', repositoryRole: 'Reader' });
  }
  return {
    status: member.status,
    everywhere,
    repositories: matching([...rows.values()], q, (x) => x.name),
    hiddenRepositoryCount: 0,
    accessRevision: '42',
  };
}

const clients = {
  claudeCode: { clientId: 'https://claude.ai/oauth/claude-code-client-metadata', clientName: 'Claude Code' },
  vscode: { clientId: 'https://vscode.dev/oauth/client-metadata.json', clientName: 'Visual Studio Code' },
  cli: { clientId: 'https://clients.corfedo.ai/cli.json', clientName: 'Corfedo CLI' },
};

/** The signed-in clients of people: most use an MCP client, some the CLI. */
function signedInClients(actorId: string): BrowserClientConnection[] {
  const index = people.findIndex((x) => x.actorId === actorId);
  if (index < 0) return [];
  const chosen = [clients.claudeCode, index % 3 === 0 ? clients.cli : clients.vscode];
  return chosen.map((client, n): BrowserClientConnection => ({
    ...client,
    clientConnectionId: exampleId('a0c0cc10', index * 4 + n),
    actorId,
    resource: 'https://corfedo.acme.example/mcp',
    kind: 'Interactive',
    actorKind: 'User',
    keyIds: [],
    repositorySelection: { mode: 'All', count: 0 },
    createdByActorId: actorId,
    capabilities: ['corfedo:repositories:code:read', 'corfedo:repositories:dependencies:read'],
    status: 'Active',
    createdAt: ago((20 + index * 3 + n * 11) * days),
    lastUsedAt: ago((index + 1) * (n + 1) * hours),
    revision: '1',
  }));
}

/** The example repositories, by name. */
function exampleRepositories() {
  return Object.values(repositories)
    .filter((x): x is repositories.ExampleRepository => !Array.isArray(x))
    .toSorted((a, b) => a.name.localeCompare(b.name));
}

/** The example workspace's people, service accounts and groups of the requested kinds. */
function directory(kinds: string[]): BrowserDirectoryEntry[] {
  const all = kinds.length === 0;
  return [
    ...(all || kinds.includes('User') ? people.map((x) => ({ id: x.actorId, name: x.name, kind: 'User' as const })) : []),
    ...(all || kinds.includes('ServiceAccount')
      ? serviceAccounts.map((x) => ({ id: x.actorId, name: x.name, kind: 'ServiceAccount' as const }))
      : []),
    ...(all || kinds.includes('Group')
      ? exampleGroups().map((x) => ({ id: x.summary.groupId, name: x.summary.name, kind: 'Group' as const }))
      : []),
  ].toSorted((a, b) => a.name.localeCompare(b.name));
}

export const accessRoutes = (): ExampleRoute[] => [
  get<BrowserTenantData, BrowserTenantResponses>('/web-api/workspace', () => ({
    ...exampleWorkspace,
    accessRevision: '42',
    permissions,
    searchDiagnosticsAllowed: true,
    searchDiagnostics: 'Administrators',
    baseRepositoryRole: 'None',
    repositoryPermissions,
    showNetworkAddresses: false,
    // The demo deployment keeps its audit log 30 days (CORFEDO_Audit__Retention), as its privacy notice says.
    auditRetention: { retention: '30.00:00:00' },
  })),
  get<BrowserMembersData, BrowserMembersResponses>('/web-api/members', ({ query }) => {
    // The showcase has no removed members.
    if (query.text('removed') === 'true') return { accessRevision: '42', members: [] };
    const { role, status, kind, groupId } = {
      role: query.text('role'),
      status: query.text('status'),
      kind: query.text('kind'),
      groupId: query.text('groupId'),
    };
    const page = paged(
      matching(exampleMembers(), query.text('q'), (x) => `${x.displayName} ${x.email ?? ''}`).filter(
        (member) =>
          (!role || member.role === role) &&
          (!status || member.status.some((item) => item === status)) &&
          (!kind || (member.isServiceAccount ? 'ServiceAccount' : 'User') === kind) &&
          (!groupId || member.groups.some((group) => group.groupId === groupId)),
      ),
      query,
    );
    return { accessRevision: '42', members: page.rows, nextCursor: page.nextCursor };
  }),
  get<BrowserMemberData, BrowserMemberResponses>('/web-api/members/{actorId}', ({ path }) => {
    const member = findMember(path.actorId);
    const tenantRoles = exampleGroups()
      .filter((entry) => member.groups.some((group) => group.groupId === entry.summary.groupId))
      .flatMap((entry) =>
        entry.summary.tenantRoles.map((role) => ({ role, group: { groupId: entry.summary.groupId, name: entry.summary.name } })),
      );
    return { member, tenantRoles, accessRevision: '42' };
  }),
  get<BrowserMemberRepositoryAccessData, BrowserMemberRepositoryAccessResponses>(
    '/web-api/members/{actorId}/repository-access',
    ({ path, query }) => memberRepositoryAccess(path.actorId, query.text('q')),
  ),
  get<BrowserClientConnectionsData, BrowserClientConnectionsResponses>('/web-api/client-connections', ({ query }) => {
    const actorId = query.text('actorId');
    return { connections: query.text('scope') === 'Tenant' && actorId ? [...signedInClients(actorId), ...exampleKeys(actorId)] : [] };
  }),
  get<BrowserApiKeyPolicyData, BrowserApiKeyPolicyResponses>('/web-api/api-key-policy', () => ({
    personalApiKeys: 'Enabled',
    personalMaxLifetimeDays: 90,
    serviceMaxLifetimeDays: 180,
    personalKeysEnabled: true,
    personalDefaultLifetime: '30.00:00:00',
    personalMaximumLifetime: '90.00:00:00',
    serviceMaximumLifetime: '180.00:00:00',
    installationDefaults: { enabled: true, defaultLifetime: '30.00:00:00', maximumLifetime: '365.00:00:00' },
    revision: '5',
  })),
  get<BrowserDirectoryData, BrowserDirectoryResponses>('/web-api/directory', ({ query }) => {
    const page = paged(
      matching(directory(query.all('kind')), query.text('q'), (x) => x.name ?? ''),
      query,
    );
    return { entries: page.rows, nextCursor: page.nextCursor };
  }),
  get<BrowserRepositoryCandidatesData, BrowserRepositoryCandidatesResponses>(
    '/web-api/repositories/{repositoryId}/access/candidates',
    ({ query }) => {
      const page = paged(
        matching(directory(['User', 'Group']), query.text('q'), (x) => x.name ?? ''),
        query,
      );
      return { entries: page.rows, nextCursor: page.nextCursor };
    },
  ),
  get<BrowserRepositoryChoicesData, BrowserRepositoryChoicesResponses>('/web-api/repository-choices', ({ query }) => {
    const page = paged(
      matching(exampleRepositories(), query.text('q'), (x) => x.name),
      query,
    );
    return {
      repositories: page.rows.map((x) => ({ ...x, provider: 'GitHub', forgeHost: 'github.com', codeReadable: true })),
      nextCursor: page.nextCursor,
    };
  }),
];
