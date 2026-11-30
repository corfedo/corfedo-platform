import { describe, expect, it } from 'vitest';
import type {
  BrowserAiProvider,
  BrowserForgeConnection,
  BrowserIntegrationSummary,
  BrowserSignInConnectionSummary,
} from '../../api/generated';
import {
  attentionItems,
  clientAccessCondition,
  integrationsCondition,
  repositoriesCondition,
  setupSteps,
  signInCondition,
  sourcesCondition,
  unfinishedItems,
} from './overview';

const connection = (extra: Partial<BrowserForgeConnection>): BrowserForgeConnection =>
  ({
    forgeConnectionId: crypto.randomUUID(),
    provider: 'GitHub',
    credentialKind: 'GitHubToken',
    name: 'GitHub',
    forgeOrigin: 'https://github.com',
    enabled: true,
    revision: '1',
    health: 'Healthy',
    credentialRotatedAt: '2026-10-01T00:00:00Z',
    liveSync: 'NotConfigured',
    repositoryCount: 3,
    ...extra,
  }) as BrowserForgeConnection;

const signIn = (extra: Partial<BrowserSignInConnectionSummary>): BrowserSignInConnectionSummary => ({
  connectionId: crypto.randomUUID(),
  name: 'Okta',
  state: 'Enabled',
  managed: false,
  allowed: true,
  preferred: false,
  template: 'Okta',
  issuer: 'https://acme.okta.com',
  hasCandidate: false,
  revision: '1',
  readsGroups: false,
  ...extra,
});

const integration = (extra: Partial<BrowserIntegrationSummary>): BrowserIntegrationSummary => ({
  installationId: crypto.randomUUID(),
  provider: 'Slack',
  externalWorkspaceId: 'T1',
  externalWorkspaceName: 'Acme',
  status: 'Active',
  installedAt: '2026-10-25T00:00:00Z',
  revision: '1',
  missingScopes: [],
  app: { appId: 'a', name: 'Corfedo', own: true, disabled: false },
  ...extra,
});

describe('settings overview conditions', () => {
  it('leads integrations with those that need attention and counts the suspended ones', () => {
    expect(integrationsCondition([])).toEqual({
      summary: 'No integrations yet',
      detail: 'Add Slack or Microsoft Teams so people can ask from chat.',
    });
    expect(integrationsCondition([integration({})])).toEqual({ problem: undefined, summary: '1 integration' });
    expect(
      integrationsCondition([integration({ status: 'ReauthorizationRequired' }), integration({ status: 'Suspended' }), integration({})]),
    ).toEqual({ problem: '1 integration needs attention', summary: '3 integrations · 1 suspended' });
  });

  it('leads sources with connections that need attention and names the latest discovery', () => {
    expect(sourcesCondition([])).toEqual({ summary: 'No connections yet', detail: 'Add a connection to bring in repositories.' });
    const result = sourcesCondition([
      connection({ health: 'NeedsAttention', lastDiscoveryAt: '2026-10-01T12:00:00Z' }),
      connection({ health: 'Disabled', lastDiscoveryAt: '2026-10-20T12:00:00Z' }),
      connection({}),
    ]);
    expect(result.problem).toBe('1 connection needs attention');
    expect(result.summary).toBe('3 connections · 1 disabled');
    expect(result.detail).toMatch(/^Last discovery /);
    expect(result.detail).toContain('2026');
    expect(sourcesCondition([connection({})])).toEqual({ problem: undefined, summary: '1 connection', detail: 'No discovery yet' });
  });

  it('leads repositories with failed indexing and counts the rest', () => {
    expect(repositoriesCondition({ total: 0, gone: 0, indexingOff: 0, statuses: [], builds: [] })).toEqual({
      summary: 'No repositories yet',
    });
    expect(
      repositoriesCondition({
        total: 10,
        gone: 0,
        indexingOff: 0,
        statuses: [
          { status: 'Searchable', repositories: 7 },
          { status: 'Unavailable', repositories: 1 },
          { status: 'Failed', repositories: 1 },
          { status: 'NotIndexed', repositories: '1' },
        ],
        builds: [
          { state: 'InProgress', repositories: 1 },
          { state: 'Failed', repositories: 2 },
        ],
      }),
    ).toEqual({
      problem: '2 repositories failed to index · 1 unavailable',
      summary: '7 searchable of 10',
      detail: '1 indexing · 1 not indexed',
    });
    expect(
      repositoriesCondition({ total: 2, gone: 0, indexingOff: 0, statuses: [{ status: 'Searchable', repositories: 2 }], builds: [] }),
    ).toEqual({ problem: undefined, summary: '2 searchable of 2', detail: undefined });
    expect(
      repositoriesCondition({ total: 2, gone: 0, indexingOff: 1, statuses: [{ status: 'Searchable', repositories: 2 }], builds: [] })
        .detail,
    ).toBe('1 indexing off');
  });

  it('states which coding agents and whether the API may connect', () => {
    const policy = {
      apiAccess: 'AllMembers' as const,
      apiGroups: [],
      mcpAccess: 'AllMembers' as const,
      mcpGroups: [],
      callerGroups: [],
      mcpClients: 'All' as const,
      selectedMcpClients: [],
      revision: '1',
      catalogue: [{ name: 'claude-code', displayName: 'Claude Code', clientIds: [] }],
    };
    expect(clientAccessCondition(policy)).toEqual({ summary: 'All coding agents allowed', detail: 'SDK and API access on' });
    expect(
      clientAccessCondition({
        ...policy,
        mcpClients: 'Selected',
        selectedMcpClients: ['claude-code', 'https://c.test/c.json'],
        apiAccess: 'Off' as const,
      }),
    ).toEqual({ summary: '1 coding agent allowed · 1 custom', detail: 'SDK and API access off' });
    expect(clientAccessCondition({ ...policy, mcpAccess: 'Off' }).summary).toBe('Coding agents off');
    expect(clientAccessCondition({ ...policy, apiAccess: 'Groups', mcpAccess: 'Groups' })).toEqual({
      summary: 'All coding agents allowed for selected groups',
      detail: 'SDK and API access for selected groups',
    });
  });

  it('names the sign-in connections, the one offered first and unactivated changes', () => {
    expect(signInCondition([])).toEqual({ summary: 'No connection yet', detail: 'Add one so teammates can sign in.' });
    expect(signInCondition([signIn({ template: 'Bundled' })]).summary).toBe('Bundled account service');
    expect(signInCondition([signIn({ name: 'Microsoft', preferred: true }), signIn({ hasCandidate: true })])).toEqual({
      summary: '2 connections · Microsoft offered first',
      detail: '1 with unactivated changes',
    });
  });

  it('counts the required setup steps and keeps AI and sign-in for teammates optional', () => {
    const empty = setupSteps({
      sources: [],
      repositories: { total: 0, gone: 0, indexingOff: 0, statuses: [], builds: [] },
      clientConnected: false,
      providers: [],
      profiles: [],
      signIn: [signIn({ template: 'Bundled' })],
    });
    expect(empty.map((step) => [step.key, step.status, step.optional ?? false])).toEqual([
      ['source', 'todo', false],
      ['repositories', 'todo', false],
      ['indexing', 'todo', false],
      ['agent', 'todo', false],
      ['ai', 'todo', true],
      ['sign-in', 'todo', true],
    ]);
    const indexing = setupSteps({
      sources: [connection({})],
      repositories: { total: 40, gone: 0, indexingOff: 0, statuses: [{ status: 'Searchable', repositories: 12 }], builds: [] },
      clientConnected: false,
    });
    expect(indexing.map((step) => step.status)).toEqual(['done', 'done', 'done', 'todo']);
    expect(indexing[2].detail).toBe('12 of 40 searchable. Search works on those already.');
    expect(
      setupSteps({
        sources: [connection({})],
        repositories: { total: 40, gone: 0, indexingOff: 0, statuses: [], builds: [] },
        clientConnected: true,
      })[2].status,
    ).toBe('progress');
    const mcpOff = setupSteps({
      sources: [],
      repositories: { total: 0, gone: 0, indexingOff: 0, statuses: [], builds: [] },
      clientConnected: false,
      mcpEnabled: false,
    });
    expect(mcpOff.map((step) => step.key)).toEqual(['source', 'repositories', 'indexing']);
  });

  it('lists failed provider tests and connections needing attention, and unactivated sign-in changes separately', () => {
    const provider = {
      providerConnectionId: 'p1',
      name: 'Anthropic',
      kind: 'Anthropic',
      protocol: 'AnthropicMessages',
      settings: {},
      credentialType: 'ApiKey',
      enabled: true,
      revision: '1',
      prices: [],
      limits: [],
      models: [],
      modelsTruncated: false,
      lastTest: { testedAt: '2026-10-24T10:00:00Z', failure: 'RejectedCredential' },
    } as BrowserAiProvider;
    const items = attentionItems({
      providers: [provider, { ...provider, providerConnectionId: 'p2', enabled: false }],
      sources: [connection({ health: 'NeedsAttention', name: 'GitHub' })],
      integrations: [
        integration({ provider: 'Teams', externalWorkspaceName: 'Northwind Traders', status: 'ReauthorizationRequired' }),
        integration({ status: 'Suspended' }),
        integration({
          health: {
            awaitingFirstRequest: false,
            unanswered: {
              inboundId: 'q',
              receivedAt: '2026-10-25T10:00:00Z',
              source: 'DirectMessage',
              status: 'NotAnswered',
              reason: 'RunFailed',
              attempts: 0,
            },
          },
        }),
      ],
      repositories: {
        total: 3,
        gone: 0,
        indexingOff: 0,
        statuses: [
          { status: 'Searchable', repositories: 1 },
          { status: 'Unavailable', repositories: 2 },
        ],
        builds: [{ state: 'Failed', repositories: 1 }],
      },
    });
    expect(items.map((item) => item.title)).toEqual([
      'Anthropic: the last test rejected the API key.',
      'GitHub needs attention.',
      'Microsoft Teams for Northwind Traders needs reconnecting.',
      'Slack for Acme did not answer recent questions.',
      '1 repository failed to index.',
      '2 repositories are unavailable to search.',
    ]);
    expect(
      unfinishedItems([
        signIn({ name: 'Microsoft', state: 'Enabled', hasCandidate: true }),
        signIn({ state: 'Enabled' }),
        signIn({ name: 'Okta', state: 'Draft', hasCandidate: true }),
        signIn({ name: 'Google', state: 'Tested', hasCandidate: true }),
        signIn({ name: 'Corporate', state: 'Enabled', hasCandidate: true, managed: true }),
      ]).map((item) => [item.title, item.detail]),
    ).toEqual([
      ['Microsoft has unactivated changes.', 'Sign-in continues to use the active configuration.'],
      ['Okta is not active yet.', 'Test a sign-in, then activate it, or remove it.'],
      ['Google is not active yet.', 'Activate it, or remove it.'],
    ]);
  });
});
