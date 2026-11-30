import type {
  BrowserClientConnection,
  BrowserMemberStatus,
  BrowserServiceAccount,
  BrowserServiceAccountData,
  BrowserServiceAccountResponses,
  BrowserServiceAccountsData,
  BrowserServiceAccountsResponses,
} from '../../api/generated';
import { get, type ExampleRoute } from '../example/client';
import { ago, days, exampleId, hours } from './example';
import { daniel, jonas, maya, sofia } from './people';
import { axum, nowInAndroid, payments, platform } from './repositories';

/** The service accounts of the example workspace. */
export const serviceAccounts = [
  { actorId: 'a0c0ac00-0000-4000-8000-000000000001', name: 'CI indexer' },
  { actorId: 'a0c0ac00-0000-4000-8000-000000000002', name: 'Release bot' },
  { actorId: 'a0c0ac00-0000-4000-8000-000000000003', name: 'Slack app' },
  { actorId: 'a0c0ac00-0000-4000-8000-000000000004', name: 'Dependency export' },
];

/** A service account's member status: a disabled account keeps it out. */
export const serviceAccountStatus = (account: BrowserServiceAccount): BrowserMemberStatus[] => [
  account.state === 'Disabled' ? 'AccountDisabled' : 'Active',
];

export function exampleServiceAccounts(): BrowserServiceAccount[] {
  const [indexer, release, slack, exporter] = serviceAccounts as [
    (typeof serviceAccounts)[0],
    (typeof serviceAccounts)[0],
    (typeof serviceAccounts)[0],
    (typeof serviceAccounts)[0],
  ];
  return [
    {
      ...indexer,
      description: 'Reads every repository to check builds from CI after each merge.',
      state: 'Active',
      tenantRoles: ['RepositoryReader'],
      repositoryReaderIds: [],
      keyCount: 1,
      createdByActorId: daniel.actorId,
      createdAt: ago(212 * days),
      revision: '6',
    },
    {
      ...release,
      description: 'Writes release notes from merged changes.',
      state: 'Active',
      tenantRoles: [],
      repositoryReaderIds: [axum.repositoryId, nowInAndroid.repositoryId],
      keyCount: 1,
      createdByActorId: sofia.actorId,
      createdAt: ago(148 * days),
      revision: '3',
    },
    {
      ...slack,
      description: 'Answers questions in #eng-help with the Slack integration.',
      state: 'Active',
      tenantRoles: [],
      repositoryReaderIds: [...payments, ...platform].map((x) => x.repositoryId),
      keyCount: 1,
      createdByActorId: jonas.actorId,
      createdAt: ago(61 * days),
      revision: '2',
    },
    {
      ...exporter,
      description: 'Exported dependency lists for the yearly license review.',
      state: 'Disabled',
      tenantRoles: ['RepositoryReader'],
      repositoryReaderIds: [],
      keyCount: 0,
      createdByActorId: maya.actorId,
      createdAt: ago(330 * days),
      revision: '4',
    },
  ];
}

const code = 'corfedo:repositories:code:read',
  dependencies = 'corfedo:repositories:dependencies:read',
  security = 'corfedo:repositories:security:read';
const ai = 'corfedo:ai:invoke';
const resource = 'https://corfedo.acme.example/';

function key(
  n: number,
  actorId: string,
  label: string,
  capabilities: string[],
  fields: Partial<BrowserClientConnection>,
): BrowserClientConnection {
  return {
    clientConnectionId: exampleId('a0c0cc00', n),
    actorId,
    clientId: exampleId('a0c0cd00', n),
    resource,
    kind: 'ApiKey',
    actorKind: 'ServiceAccount',
    label,
    keyIds: [exampleId('a0c0ce00', n)],
    repositorySelection: { mode: 'All', count: 0 },
    createdByActorId: daniel.actorId,
    capabilities,
    status: 'Active',
    createdAt: ago(30 * days),
    revision: '1',
    ...fields,
  };
}

/**
 * The API keys of the service accounts. The CI indexer's key leaked in a build log: it was revoked, and its replacement can only read
 * code.
 */
export function exampleKeys(actorId: string): BrowserClientConnection[] {
  const [indexer, release, slack] = serviceAccounts.map((x) => x.actorId);
  const keys = [
    key(1, indexer!, 'CI indexer (replacement)', [code], {
      createdAt: ago(6 * days + 3 * hours),
      lastUsedAt: ago(2 * hours),
      expiresAt: ago(-84 * days),
    }),
    key(2, indexer!, 'CI indexer', [code, dependencies, security], {
      status: 'Revoked',
      createdAt: ago(212 * days),
      lastUsedAt: ago(6 * days + 4 * hours),
      expiresAt: ago(-153 * days),
    }),
    key(3, release!, 'Release notes', [code], {
      createdByActorId: sofia.actorId,
      repositorySelection: { mode: 'Only', count: 2 },
      createdAt: ago(81 * days),
      lastUsedAt: ago(1 * days),
      expiresAt: ago(-9 * days),
    }),
    key(4, slack!, 'Slack answers', [code, dependencies, ai], {
      createdByActorId: jonas.actorId,
      createdAt: ago(61 * days),
      lastUsedAt: ago(14),
      expiresAt: ago(-119 * days),
    }),
  ];
  return keys.filter((x) => x.actorId === actorId);
}

export const serviceAccountRoutes = (): ExampleRoute[] => [
  get<BrowserServiceAccountsData, BrowserServiceAccountsResponses>('/web-api/service-accounts', () => ({
    serviceAccounts: exampleServiceAccounts(),
  })),
  get<BrowserServiceAccountData, BrowserServiceAccountResponses>('/web-api/service-accounts/{actorId}', ({ path }) => {
    const account = exampleServiceAccounts().find((x) => x.actorId === path.actorId);
    if (!account) throw new Error('This service account does not exist in the example workspace.');
    return account;
  }),
];
