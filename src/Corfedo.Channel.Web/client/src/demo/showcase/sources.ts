import type {
  BrowserDiscoveryRule,
  BrowserDiscoveryRuleEntriesData,
  BrowserDiscoveryRuleEntriesResponses,
  BrowserDiscoveryRuleEntry,
  BrowserDiscoveryRulesData,
  BrowserDiscoveryRulesResponses,
  BrowserForgeConnection,
  BrowserForgeConnectionData,
  BrowserForgeConnectionResponses,
  BrowserForgeConnectionsData,
  BrowserForgeConnectionsResponses,
  BrowserSyncActivityData,
  BrowserSyncActivityResponses,
  BrowserSyncRun,
} from '../../api/generated';
import { get, paged, type ExampleRoute } from '../example/client';
import { ago, days, exampleId, hours } from './example';
import { daniel, sofia } from './people';
import { moshi, okhttp, retrofit } from './repositories';

const github = exampleId('a0c0c100', 1),
  gitlab = exampleId('a0c0c100', 2);
export const exampleSourceIds = [github, gitlab];
export const exampleGitHubSource = { forgeConnectionId: github, name: 'GitHub · acme' };
const allServices = exampleId('a0c0c200', 1),
  mobile = exampleId('a0c0c200', 2),
  data = exampleId('a0c0c200', 3),
  partners = exampleId('a0c0c200', 4);

/**
 * The GitHub organization, paused by the provider's rate limit until shortly after the page load, and the GitLab group, whose token
 * expires in nine days.
 */
function exampleSourceConnections(): BrowserForgeConnection[] {
  return [
    {
      ...exampleGitHubSource,
      provider: 'GitHub',
      credentialKind: 'GitHubApp',
      forgeOrigin: 'https://github.com',
      enabled: true,
      revision: '11',
      health: 'NeedsAttention',
      lastCheckedAt: ago(4),
      lastSucceededAt: ago(34),
      lastErrorCategory: 'RateLimited',
      lastErrorAt: ago(4),
      credentialRotatedAt: ago(63 * days),
      liveSync: 'NotConfigured',
      repositoryCount: 168,
      lastDiscoveryAt: ago(5 * hours),
      changeCheckMinutes: 15,
      discoveryMinutes: 360,
      minimumChangeCheckMinutes: 5,
      minimumDiscoveryMinutes: 60,
      lastChangeCheckAt: ago(34),
      nextChangeCheckAt: ago(-11),
      nextDiscoveryAt: ago(-55),
      rateLimitedUntil: ago(-11),
    },
    {
      forgeConnectionId: gitlab,
      provider: 'GitLab',
      credentialKind: 'GitLabToken',
      name: 'GitLab · acme/data',
      forgeOrigin: 'https://gitlab.com',
      enabled: true,
      revision: '6',
      health: 'Healthy',
      lastCheckedAt: ago(9),
      lastSucceededAt: ago(9),
      credentialExpiresAt: ago(-9 * days),
      credentialRotatedAt: ago(356 * days),
      liveSync: 'Unsupported',
      repositoryCount: 45,
      lastDiscoveryAt: ago(2 * hours + 10),
      changeCheckMinutes: 30,
      discoveryMinutes: 720,
      minimumChangeCheckMinutes: 5,
      minimumDiscoveryMinutes: 60,
      lastChangeCheckAt: ago(9),
      nextChangeCheckAt: ago(-21),
      nextDiscoveryAt: ago(-(9 * hours + 50)),
    },
  ];
}

function exampleRules(): BrowserDiscoveryRule[] {
  const rule = (
    ruleId: string,
    forgeConnectionId: string,
    fields: Omit<BrowserDiscoveryRule, 'ruleId' | 'forgeConnectionId' | 'revision'>,
  ) => ({ ruleId, forgeConnectionId, revision: '3', ...fields });
  return [
    rule(allServices, github, {
      name: 'Services',
      owner: 'acme',
      includeArchived: false,
      enabled: true,
      include: ['*'],
      exclude: ['*-archive', 'sandbox-*'],
      indexAutomatically: true,
      neverIndexedRepositories: 0,
    }),
    rule(mobile, github, {
      name: 'Mobile apps',
      owner: 'acme-mobile',
      includeArchived: false,
      enabled: true,
      include: ['android-*', 'ios-*'],
      exclude: [],
      indexAutomatically: true,
      neverIndexedRepositories: 2,
    }),
    rule(partners, github, {
      name: 'Partner SDKs',
      includeArchived: false,
      enabled: true,
      listedRepositories: 4,
      include: [],
      exclude: [],
      indexAutomatically: true,
      neverIndexedRepositories: 0,
    }),
    rule(data, gitlab, {
      name: 'Data platform',
      owner: 'acme/data',
      includeArchived: true,
      enabled: true,
      include: ['*'],
      exclude: ['notebooks-*'],
      indexAutomatically: false,
      neverIndexedRepositories: 7,
    }),
  ];
}

function exampleEntries(ruleId: string): BrowserDiscoveryRuleEntry[] {
  if (ruleId !== partners) return [];
  return [
    { repository: okhttp.name, outcome: 'AlreadyPresent', repositoryId: okhttp.repositoryId, checkedAt: ago(5 * hours) },
    { repository: retrofit.name, outcome: 'AlreadyPresent', repositoryId: retrofit.repositoryId, checkedAt: ago(5 * hours) },
    { repository: moshi.name, outcome: 'Added', repositoryId: moshi.repositoryId, checkedAt: ago(5 * hours) },
    { repository: 'acme-partners/bank-connector', outcome: 'NoAccess', checkedAt: ago(5 * hours) },
  ];
}

/** Discovery and change checks of the last two days; a discovery that failed while GitHub was unreachable was retried by hand. */
function exampleRuns(): BrowserSyncRun[] {
  const counts = {
    repositoriesSeen: 0,
    repositoriesSelected: 0,
    repositoriesAdded: 0,
    repositoriesNoLongerMatched: 0,
    repositoriesUnavailable: 0,
    repositoriesChecked: 0,
    repositoriesToCheck: 0,
    repositoriesChanged: 0,
    buildsRequested: 0,
    repositoriesFailed: 0,
  };
  const run = (
    n: number,
    fields: Partial<BrowserSyncRun> & Pick<BrowserSyncRun, 'kind' | 'forgeConnectionId' | 'status' | 'startedAt'>,
  ): BrowserSyncRun => ({ runId: exampleId('a0c0c300', n), trigger: 'Scheduled', ...counts, ...fields });
  const rule = (ruleId: string) => ({ ruleId, ruleName: exampleRules().find((x) => x.ruleId === ruleId)!.name });
  return [
    run(1, {
      kind: 'ChangeCheck',
      forgeConnectionId: github,
      status: 'LimitReached',
      startedAt: ago(4),
      completedAt: ago(3),
      failureCategory: 'RateLimited',
      waitingUntil: ago(-11),
      repositoriesToCheck: 168,
      repositoriesChecked: 97,
      repositoriesChanged: 12,
      buildsRequested: 12,
    }),
    run(2, {
      kind: 'ChangeCheck',
      forgeConnectionId: gitlab,
      status: 'Completed',
      startedAt: ago(9),
      completedAt: ago(8),
      repositoriesToCheck: 45,
      repositoriesChecked: 45,
      repositoriesChanged: 3,
      buildsRequested: 3,
    }),
    run(3, {
      kind: 'ChangeCheck',
      forgeConnectionId: github,
      status: 'Completed',
      startedAt: ago(34),
      completedAt: ago(32),
      repositoriesToCheck: 168,
      repositoriesChecked: 168,
      repositoriesChanged: 21,
      buildsRequested: 21,
    }),
    run(4, {
      kind: 'Discovery',
      forgeConnectionId: gitlab,
      ...rule(data),
      status: 'Completed',
      startedAt: ago(2 * hours + 10),
      completedAt: ago(2 * hours + 9),
      repositoriesSeen: 58,
      repositoriesSelected: 45,
      repositoriesAdded: 1,
    }),
    run(5, {
      kind: 'Discovery',
      forgeConnectionId: github,
      ...rule(allServices),
      trigger: 'Manual',
      requestedBy: daniel.actorId,
      requestedByName: daniel.name,
      status: 'Completed',
      startedAt: ago(5 * hours),
      completedAt: ago(5 * hours - 2),
      repositoriesSeen: 214,
      repositoriesSelected: 131,
      repositoriesAdded: 2,
      repositoriesNoLongerMatched: 1,
    }),
    run(6, {
      kind: 'Discovery',
      forgeConnectionId: github,
      ...rule(mobile),
      trigger: 'Manual',
      requestedBy: daniel.actorId,
      requestedByName: daniel.name,
      status: 'Completed',
      startedAt: ago(5 * hours),
      completedAt: ago(5 * hours - 1),
      repositoriesSeen: 37,
      repositoriesSelected: 33,
    }),
    run(7, {
      kind: 'Discovery',
      forgeConnectionId: github,
      ...rule(partners),
      trigger: 'Manual',
      requestedBy: daniel.actorId,
      requestedByName: daniel.name,
      status: 'Completed',
      startedAt: ago(5 * hours),
      completedAt: ago(5 * hours - 1),
      repositoriesSeen: 4,
      repositoriesSelected: 3,
      repositoriesAdded: 1,
      repositoriesUnavailable: 1,
    }),
    run(8, {
      kind: 'Discovery',
      forgeConnectionId: github,
      ...rule(allServices),
      status: 'Cancelled',
      startedAt: ago(5 * hours + 40),
      completedAt: ago(5 * hours + 38),
      failureCategory: 'Unreachable',
      repositoriesSeen: 40,
    }),
    run(9, {
      kind: 'Discovery',
      forgeConnectionId: github,
      ...rule(allServices),
      status: 'Completed',
      startedAt: ago(11 * hours + 40),
      completedAt: ago(11 * hours + 37),
      repositoriesSeen: 213,
      repositoriesSelected: 130,
    }),
    run(10, {
      kind: 'Discovery',
      forgeConnectionId: gitlab,
      ...rule(data),
      trigger: 'Manual',
      requestedBy: sofia.actorId,
      requestedByName: sofia.name,
      status: 'Completed',
      startedAt: ago(1 * days + 3 * hours),
      completedAt: ago(1 * days + 3 * hours - 1),
      repositoriesSeen: 57,
      repositoriesSelected: 44,
      repositoriesAdded: 3,
    }),
  ];
}

const find = <T>(rows: T[], match: (row: T) => boolean, what: string) => {
  const row = rows.find(match);
  if (!row) throw new Error(`This ${what} does not exist in the example workspace.`);
  return row;
};

export const sourceRoutes = (): ExampleRoute[] => [
  get<BrowserForgeConnectionsData, BrowserForgeConnectionsResponses>('/web-api/forge-connections', () => ({
    connections: exampleSourceConnections(),
  })),
  get<BrowserForgeConnectionData, BrowserForgeConnectionResponses>('/web-api/forge-connections/{connectionId}', ({ path }) =>
    find(exampleSourceConnections(), (x) => x.forgeConnectionId === path.connectionId, 'connection'),
  ),
  get<BrowserDiscoveryRulesData, BrowserDiscoveryRulesResponses>('/web-api/discovery-rules', () => ({ rules: exampleRules() })),
  get<BrowserDiscoveryRuleEntriesData, BrowserDiscoveryRuleEntriesResponses>('/web-api/discovery-rules/{ruleId}/entries', ({ path }) => ({
    entries: exampleEntries(path.ruleId),
  })),
  get<BrowserSyncActivityData, BrowserSyncActivityResponses>('/web-api/sync-activity', ({ query }) => {
    const [connectionId, ruleId, kind] = [query.text('connectionId'), query.text('ruleId'), query.text('kind')];
    const page = paged(
      exampleRuns().filter(
        (run) =>
          (!connectionId || run.forgeConnectionId === connectionId) && (!ruleId || run.ruleId === ruleId) && (!kind || run.kind === kind),
      ),
      query,
      20,
    );
    return { runs: page.rows, nextCursor: page.nextCursor };
  }),
];
