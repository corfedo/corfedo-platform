import type {
  BrowserAiManagedProfile,
  BrowserAiProvider,
  BrowserClientPolicy,
  BrowserForgeConnection,
  BrowserIntegrationSummary,
  BrowserRepositoryBuildState,
  BrowserRepositoryDirectorySummary,
  BrowserRepositoryStatus,
  BrowserSignInConnectionSummary,
} from '../../api/generated';
import { formatDate } from '../../lib/time';
import { credentialFull } from '../aiSettings/model';
import { integrationAttention } from '../integrations/integrations';
import { providerNames } from '../integrations/providers/names';

/**
 * An overview tile's condition: a problem leads when there is one, then a summary line and a muted detail.
 */
export type Condition = { problem?: string; summary: string; detail?: string };

const plural = (count: number, one: string, many: string) => `${count.toLocaleString('en-US')} ${count === 1 ? one : many}`;

export function sourcesCondition(connections: BrowserForgeConnection[]): Condition {
  if (connections.length === 0) return { summary: 'No connections yet', detail: 'Add a connection to bring in repositories.' };
  const attention = connections.filter((connection) => connection.health === 'NeedsAttention').length;
  const disabled = connections.filter((connection) => connection.health === 'Disabled').length;
  const discovered = connections
    .map((connection) => connection.lastDiscoveryAt)
    .filter((value): value is string => !!value)
    .sort()
    .at(-1);
  return {
    problem: attention ? `${plural(attention, 'connection needs', 'connections need')} attention` : undefined,
    summary: [
      plural(connections.length, 'connection', 'connections'),
      disabled ? `${disabled.toLocaleString('en-US')} disabled` : undefined,
    ]
      .filter(Boolean)
      .join(' · '),
    detail: discovered ? `Last discovery ${formatDate(discovered)}` : 'No discovery yet',
  };
}

export const statusCount = (summary: BrowserRepositoryDirectorySummary, status: BrowserRepositoryStatus) =>
  Number(summary.statuses.find((item) => item.status === status)?.repositories ?? 0);

export const buildCount = (summary: BrowserRepositoryDirectorySummary, state: BrowserRepositoryBuildState) =>
  Number(summary.builds.find((item) => item.state === state)?.repositories ?? 0);

export function repositoriesCondition(summary: BrowserRepositoryDirectorySummary): Condition {
  const count = (status: BrowserRepositoryStatus) => statusCount(summary, status);
  const failed = buildCount(summary, 'Failed'),
    unavailable = count('Unavailable');
  if (Number(summary.total) === 0) return { summary: 'No repositories yet' };
  return {
    problem:
      [
        failed ? `${plural(failed, 'repository', 'repositories')} failed to index` : undefined,
        unavailable ? `${unavailable.toLocaleString('en-US')} unavailable` : undefined,
      ]
        .filter(Boolean)
        .join(' · ') || undefined,
    summary: `${count('Searchable').toLocaleString('en-US')} searchable of ${Number(summary.total).toLocaleString('en-US')}`,
    detail:
      [
        ['Indexing', buildCount(summary, 'InProgress')],
        ['not indexed', count('NotIndexed')],
        ['indexing off', summary.indexingOff],
      ]
        .filter(([, value]) => Number(value) > 0)
        .map(([label, value]) => `${Number(value).toLocaleString('en-US')} ${String(label).toLowerCase()}`)
        .join(' · ') || undefined,
  };
}

export function clientAccessCondition(policy: BrowserClientPolicy): Condition {
  const names = new Set(policy.catalogue.map((item) => item.name));
  const catalogue = policy.selectedMcpClients.filter((entry) => names.has(entry)).length;
  const custom = policy.selectedMcpClients.length - catalogue;
  const agents =
    policy.mcpAccess === 'Off'
      ? 'Coding agents off'
      : policy.mcpClients === 'All'
        ? 'All coding agents allowed'
        : [`${plural(catalogue, 'coding agent', 'coding agents')} allowed`, custom ? `${custom.toLocaleString('en-US')} custom` : undefined]
            .filter(Boolean)
            .join(' · ');
  const api = { AllMembers: 'SDK and API access on', Groups: 'SDK and API access for selected groups', Off: 'SDK and API access off' }[
    policy.apiAccess
  ];
  const forGroups = policy.mcpAccess === 'Groups' ? ' for selected groups' : '';
  return { summary: agents + forGroups, detail: api };
}

/** The Sign-in tile: the connections, the one offered first and unactivated changes; with only the bundled account service, that service. */
export function signInCondition(connections: BrowserSignInConnectionSummary[]): Condition {
  if (connections.length === 0) return { summary: 'No connection yet', detail: 'Add one so teammates can sign in.' };
  if (connections.every((connection) => connection.template === 'Bundled'))
    return { summary: 'Bundled account service', detail: 'Members sign in with accounts in the installation’s account service' };
  const preferred = connections.find((connection) => connection.preferred);
  const pending = connections.filter((connection) => connection.hasCandidate).length;
  return {
    summary: [plural(connections.length, 'connection', 'connections'), preferred && `${preferred.name} offered first`]
      .filter(Boolean)
      .join(' · '),
    detail: pending ? `${pending.toLocaleString('en-US')} with unactivated changes` : undefined,
  };
}

export type SetupStatus = 'done' | 'progress' | 'todo';
export type SetupStep = {
  key: 'source' | 'repositories' | 'indexing' | 'agent' | 'ai' | 'sign-in';
  title: string;
  detail: string;
  status: SetupStatus;
  optional?: true;
};

export type SetupReads = {
  sources: BrowserForgeConnection[];
  repositories: BrowserRepositoryDirectorySummary;
  /** The actor has connected a client: a signed-in agent or the CLI, or an API key. */
  clientConnected: boolean;
  /** Whether the workspace lets members connect MCP clients; unknown without permission to read client access. */
  mcpEnabled?: boolean;
  providers?: BrowserAiProvider[];
  profiles?: BrowserAiManagedProfile[];
  signIn?: BrowserSignInConnectionSummary[];
};

/**
 * The empty-workspace setup: four required steps, then AI and sign-in for
 * teammates, which are optional and not counted. Indexing is done once a repository is searchable, because search works from then on; until
 * then it is in progress while repositories exist. Connect an agent is left out while MCP clients are turned off in Client access.
 */
export function setupSteps({ sources, repositories, clientConnected, mcpEnabled, providers, profiles, signIn }: SetupReads): SetupStep[] {
  const total = Number(repositories.total),
    searchable = statusCount(repositories, 'Searchable');
  const teammates =
    signIn?.some((connection) => connection.template !== 'Bundled' && connection.state === 'Enabled' && connection.allowed) ?? false;
  return [
    {
      key: 'source',
      title: 'Connect a source',
      status: sources.length ? 'done' : 'todo',
      detail: sources.length ? sources.map((source) => source.name).join(', ') : 'GitHub, GitLab, Gitea, Bitbucket, Azure DevOps or Gerrit',
    },
    {
      key: 'repositories',
      title: 'Choose repositories',
      status: total ? 'done' : 'todo',
      detail: total ? plural(total, 'repository', 'repositories') : 'A discovery rule adds the repositories to index',
    },
    {
      key: 'indexing',
      title: 'Indexing',
      status: !total ? 'todo' : searchable ? 'done' : 'progress',
      detail: !total
        ? 'Repositories become searchable as they are indexed'
        : searchable === total
          ? `${plural(total, 'repository', 'repositories')} searchable`
          : `${searchable.toLocaleString('en-US')} of ${total.toLocaleString('en-US')} searchable.${searchable ? ' Search works on those already.' : ''}`,
    },
    ...(mcpEnabled === false
      ? []
      : [
          {
            key: 'agent' as const,
            title: 'Connect an agent',
            status: clientConnected ? ('done' as const) : ('todo' as const),
            detail: clientConnected
              ? 'Connected with a coding agent, the CLI or an API key'
              : 'Claude Code, Cursor, Codex or another MCP client',
          },
        ]),
    ...(providers && profiles
      ? [
          {
            key: 'ai' as const,
            title: 'Set up AI',
            optional: true as const,
            status: providers.length && profiles.length ? ('done' as const) : providers.length ? ('progress' as const) : ('todo' as const),
            detail:
              providers.length && profiles.length
                ? `${plural(profiles.length, 'profile', 'profiles')} for members`
                : providers.length
                  ? 'Create a profile so members can ask questions.'
                  : 'A provider and a profile let members ask questions.',
          },
        ]
      : []),
    ...(signIn
      ? [
          {
            key: 'sign-in' as const,
            title: 'Let teammates sign in',
            optional: true as const,
            status: teammates ? ('done' as const) : ('todo' as const),
            detail: teammates
              ? 'Teammates sign in with your identity provider'
              : 'Microsoft Entra ID, Okta, Google or another OpenID Connect provider',
          },
        ]
      : []),
  ];
}

/** One operational problem on the overview, linked to the object or section that has it. */
export type AttentionItem = { key: string; title: string; detail?: string } & (
  | { kind: 'provider'; providerId: string }
  | { kind: 'source'; connectionId: string }
  | { kind: 'integration'; integrationId: string }
  | { kind: 'repositories'; search: { status: 'unavailable' } | { build: 'failed' } }
);

const failureTitle = (provider: BrowserAiProvider) =>
  ({
    RejectedCredential: `the last test rejected the ${credentialFull(provider.credentialType)}.`,
    Unreachable: 'the provider could not be reached in the last test.',
    Blocked: 'the deployment does not allow the provider’s address.',
    RateLimited: 'the provider limited the last test.',
    UnexpectedResponse: 'the provider answered the last test unexpectedly.',
  })[provider.lastTest!.failure!];

/** The Integrations tile: the integrations, led by those that need an administrator, with the suspended ones counted. */
export function integrationsCondition(integrations: BrowserIntegrationSummary[]): Condition {
  if (integrations.length === 0)
    return { summary: 'No integrations yet', detail: 'Add Slack or Microsoft Teams so people can ask from chat.' };
  const attention = integrations.filter((integration) => integrationAttention(integration)).length;
  const suspended = integrations.filter((integration) => integration.status === 'Suspended').length;
  return {
    problem: attention ? `${plural(attention, 'integration needs', 'integrations need')} attention` : undefined,
    summary: [
      plural(integrations.length, 'integration', 'integrations'),
      suspended ? `${suspended.toLocaleString('en-US')} suspended` : undefined,
    ]
      .filter(Boolean)
      .join(' · '),
  };
}

/**
 * Needs attention: providers whose last test failed, source connections that need attention, integrations that need reconnecting or do not
 * answer, repositories that failed to index and repositories whose index search cannot reach.
 */
export function attentionItems({
  providers = [],
  sources = [],
  integrations = [],
  repositories,
}: {
  providers?: BrowserAiProvider[];
  sources?: BrowserForgeConnection[];
  integrations?: BrowserIntegrationSummary[];
  repositories?: BrowserRepositoryDirectorySummary;
}): AttentionItem[] {
  const failed = repositories ? buildCount(repositories, 'Failed') : 0,
    unavailable = repositories ? statusCount(repositories, 'Unavailable') : 0;
  return [
    ...providers
      .filter((provider) => provider.enabled && provider.lastTest?.failure)
      .map((provider) => ({
        key: `provider-${provider.providerConnectionId}`,
        kind: 'provider' as const,
        providerId: provider.providerConnectionId,
        title: `${provider.name}: ${failureTitle(provider)}`,
        detail: 'Profiles still try to use this provider.',
      })),
    ...sources
      .filter((source) => source.health === 'NeedsAttention')
      .map((source) => ({
        key: `source-${source.forgeConnectionId}`,
        kind: 'source' as const,
        connectionId: source.forgeConnectionId,
        title: `${source.name} needs attention.`,
        detail: 'Discovery and change checks may fail until it is fixed.',
      })),
    ...integrations.flatMap((integration) => {
      const attention = integrationAttention(integration);
      return attention
        ? [
            {
              key: `integration-${integration.installationId}`,
              kind: 'integration' as const,
              integrationId: integration.installationId,
              title: `${providerNames[integration.provider]} for ${integration.externalWorkspaceName} ${attention}`,
              detail: 'People there may get no answers until it is fixed.',
            },
          ]
        : [];
    }),
    ...(failed
      ? [
          {
            key: 'repositories-failed',
            kind: 'repositories' as const,
            search: { build: 'failed' as const },
            title: `${plural(failed, 'repository', 'repositories')} failed to index.`,
            detail: 'Search uses the last successful index where there is one.',
          },
        ]
      : []),
    ...(unavailable
      ? [
          {
            key: 'repositories-unavailable',
            kind: 'repositories' as const,
            search: { status: 'unavailable' as const },
            title: `${plural(unavailable, 'repository is', 'repositories are')} unavailable to search.`,
            detail: 'Search cannot reach their index right now.',
          },
        ]
      : []),
  ];
}

const unfinishedDetail: Partial<Record<BrowserSignInConnectionSummary['state'], string>> = {
  Draft: 'Test a sign-in, then activate it, or remove it.',
  Tested: 'Activate it, or remove it.',
  Enabled: 'Sign-in continues to use the active configuration.',
};

/** Unfinished changes: draft sign-in connections, which can be removed when abandoned, and enabled ones with unactivated changes. */
export function unfinishedItems(signIn: BrowserSignInConnectionSummary[] = []) {
  return signIn
    .filter((connection) => connection.hasCandidate && !connection.managed && connection.state in unfinishedDetail)
    .map((connection) => ({
      connectionId: connection.connectionId,
      title: connection.state === 'Enabled' ? `${connection.name} has unactivated changes.` : `${connection.name} is not active yet.`,
      detail: unfinishedDetail[connection.state]!,
    }));
}
