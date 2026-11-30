import type {
  BrowserAiActorLimit,
  BrowserAiActorLimitData,
  BrowserAiActorLimitResponses,
  BrowserAiActorLimitsData,
  BrowserAiActorLimitsResponses,
  BrowserAiLimits,
  BrowserAiLimitsData,
  BrowserAiLimitsResponses,
  BrowserAiManagedProfiles,
  BrowserAiProviders,
  BrowserAiProvidersData,
  BrowserAiProvidersResponses,
  BrowserAvailableAiProfilesData,
  BrowserAvailableAiProfilesResponses,
  BrowserManagedAiProfilesData,
  BrowserManagedAiProfilesResponses,
} from '../../api/generated';
import { get, type ExampleRoute } from '../example/client';
import { ago, days, exampleId, hours } from './example';
import { exampleGroups } from './groups';
import { aiko, lukas, priya, rahul, tomasz } from './people';
import { serviceAccounts } from './serviceAccounts';

/** The Default and Fast profiles, which the client channels' agent uses. */
export const exampleProfileIds = { default: exampleId('a0c0a200', 1), fast: exampleId('a0c0a200', 3) };
const anthropic = exampleId('a0c0a100', 1),
  openAi = exampleId('a0c0a100', 2),
  azure = exampleId('a0c0a100', 3),
  ollama = exampleId('a0c0a100', 4);

const searchTools = ['search_code', 'read_file', 'list_tree', 'list_dependencies', 'find_package'];
const securityTools = ['list_security_findings', 'get_security_finding', 'list_advisories', 'get_advisory'];

/** Anthropic and OpenAI, Azure OpenAI for teams under its data agreement, and a local Ollama whose prompts stay on Acme's hardware. */
function exampleProviders(): BrowserAiProviders {
  const tested = { testedAt: ago(3 * hours) };
  return {
    providers: [
      {
        providerConnectionId: anthropic,
        name: 'Anthropic',
        kind: 'Anthropic',
        protocol: 'AnthropicMessages',
        settings: {},
        credentialType: 'ApiKey',
        enabled: true,
        revision: '9',
        lastTest: tested,
        modelsListedAt: ago(3 * hours),
        modelsTruncated: false,
        models: ['claude-opus-5-5', 'claude-sonnet-5-5', 'claude-haiku-5-5'],
        prices: [
          {
            model: 'claude-opus-5-5',
            tiers: [
              { fromInputTokens: 0, inputPerMillion: '4', outputPerMillion: '20', cacheReadPerMillion: '0.2', cacheWritePerMillion: '5' },
            ],
          },
          {
            model: 'claude-sonnet-5-5',
            tiers: [
              { fromInputTokens: 0, inputPerMillion: '2', outputPerMillion: '10', cacheReadPerMillion: '0.2', cacheWritePerMillion: '2.5' },
            ],
          },
          {
            model: 'claude-haiku-5-5',
            tiers: [
              {
                fromInputTokens: 0,
                inputPerMillion: '0.1',
                outputPerMillion: '0.5',
                cacheReadPerMillion: '0.01',
                cacheWritePerMillion: '0.125',
              },
              { fromInputTokens: 100_000, inputPerMillion: '0.5', outputPerMillion: '2.5' },
            ],
          },
        ],
        limits: ['claude-opus-5-5', 'claude-sonnet-5-5', 'claude-haiku-5-5'].map((model) => ({
          model,
          contextWindow: 1_000_000,
          maximumOutputTokens: 128_000,
          structuredOutput: true,
        })),
      },
      {
        providerConnectionId: openAi,
        name: 'OpenAI',
        kind: 'OpenAi',
        protocol: 'OpenAiResponses',
        settings: {},
        credentialType: 'ApiKey',
        enabled: true,
        revision: '4',
        lastTest: tested,
        modelsListedAt: ago(3 * hours),
        modelsTruncated: false,
        models: ['gpt-5', 'gpt-5-mini'],
        prices: [
          {
            model: 'gpt-5',
            tiers: [{ fromInputTokens: 0, inputPerMillion: '1.25', outputPerMillion: '10', cacheReadPerMillion: '0.125' }],
          },
          {
            model: 'gpt-5-mini',
            tiers: [{ fromInputTokens: 0, inputPerMillion: '0.25', outputPerMillion: '2', cacheReadPerMillion: '0.025' }],
          },
        ],
        limits: [
          { model: 'gpt-5', contextWindow: 400_000, maximumOutputTokens: 128_000, structuredOutput: true },
          { model: 'gpt-5-mini', contextWindow: 400_000, maximumOutputTokens: 128_000, structuredOutput: true },
        ],
      },
      {
        providerConnectionId: azure,
        name: 'Azure OpenAI (EU)',
        kind: 'OpenAiCompatible',
        protocol: 'ChatCompletions',
        settings: { openAiCompatible: { baseUrl: 'https://acme-eu.openai.azure.acme.example/openai/v1' } },
        credentialType: 'ApiKey',
        enabled: true,
        revision: '3',
        lastTest: { testedAt: ago(26 * hours), failure: 'RateLimited' },
        modelsListedAt: ago(8 * days),
        modelsTruncated: false,
        models: ['gpt-5'],
        prices: [
          {
            model: 'gpt-5',
            tiers: [{ fromInputTokens: 0, inputPerMillion: '1.375', outputPerMillion: '11', cacheReadPerMillion: '0.1375' }],
          },
        ],
        limits: [{ model: 'gpt-5', contextWindow: 400_000, maximumOutputTokens: 128_000, structuredOutput: true }],
      },
      {
        providerConnectionId: ollama,
        name: 'Ollama (on premises)',
        kind: 'OpenAiCompatible',
        protocol: 'ChatCompletions',
        settings: { openAiCompatible: { baseUrl: 'https://ollama.internal.acme.example/v1' } },
        credentialType: 'ApiKey',
        enabled: true,
        revision: '2',
        lastTest: { testedAt: ago(5 * hours) },
        modelsListedAt: ago(5 * hours),
        modelsTruncated: false,
        models: ['qwen3-coder:30b', 'gpt-oss:120b'],
        prices: [
          { model: 'qwen3-coder:30b', tiers: [{ fromInputTokens: 0, inputPerMillion: '0', outputPerMillion: '0' }] },
          { model: 'gpt-oss:120b', tiers: [{ fromInputTokens: 0, inputPerMillion: '0', outputPerMillion: '0' }] },
        ],
        limits: [
          { model: 'qwen3-coder:30b', contextWindow: 262_144, maximumOutputTokens: 32_768 },
          { model: 'gpt-oss:120b', contextWindow: 131_072, maximumOutputTokens: 32_768 },
        ],
      },
    ],
  };
}

export function exampleProfiles(): BrowserAiManagedProfiles {
  const groups = exampleGroups().map((x) => x.summary);
  const named = (...names: string[]) => groups.filter((x) => names.includes(x.name)).map(({ groupId, name }) => ({ groupId, name }));
  return {
    settingsRevision: '31',
    profiles: [
      {
        profileId: exampleProfileIds.default,
        name: 'Default',
        availability: 'AllMembers',
        groups: [],
        version: 6,
        revision: '6',
        isDefault: true,
        settings: {
          description: 'Answers questions about Acme code with search and file reads.',
          providerConnectionId: anthropic,
          model: 'claude-sonnet-5-5',
          subagentModel: 'claude-haiku-5-5',
          tools: [...searchTools, 'delegate'],
          modelCallBudget: 40,
          toolCallsPerResponse: 16,
          outputTokensPerCall: 16_000,
          runDeadlineSeconds: 600,
          maximumSubagentDepth: 1,
          maximumSubagentFanOut: 4,
          contextThresholdPercent: 80,
          costCap: '2.00',
        },
      },
      {
        profileId: exampleId('a0c0a200', 2),
        name: 'Deep review',
        availability: 'Groups',
        groups: named('Security', 'Application security', 'Architecture guild'),
        version: 4,
        revision: '4',
        isDefault: false,
        settings: {
          description: 'Long security and design reviews across repositories.',
          providerConnectionId: anthropic,
          model: 'claude-opus-5-5',
          subagentModel: 'claude-sonnet-5-5',
          instructions: 'Cite file paths and lines for every finding. Say when the code does not show an answer.',
          tools: [...searchTools, ...securityTools, 'delegate'],
          modelCallBudget: 120,
          toolCallsPerResponse: 24,
          outputTokensPerCall: 32_000,
          runDeadlineSeconds: 1800,
          maximumSubagentDepth: 2,
          maximumSubagentFanOut: 8,
          contextThresholdPercent: 85,
          costCap: '15.00',
        },
      },
      {
        profileId: exampleProfileIds.fast,
        name: 'Fast',
        availability: 'AllMembers',
        groups: [],
        version: 2,
        revision: '2',
        isDefault: false,
        settings: {
          description: 'Quick lookups: where something is defined and who calls it.',
          providerConnectionId: anthropic,
          model: 'claude-haiku-5-5',
          tools: ['search_code', 'read_file', 'list_tree'],
          modelCallBudget: 12,
          toolCallsPerResponse: 8,
          outputTokensPerCall: 4_000,
          runDeadlineSeconds: 120,
          costCap: '0.25',
        },
      },
      {
        profileId: exampleId('a0c0a200', 4),
        name: 'EU data only',
        availability: 'Groups',
        groups: named('Payments', 'Compliance'),
        version: 3,
        revision: '3',
        isDefault: false,
        settings: {
          description: 'Payments code stays with the EU deployment under the data agreement.',
          providerConnectionId: azure,
          model: 'gpt-5',
          tools: [...searchTools],
          modelCallBudget: 40,
          toolCallsPerResponse: 16,
          outputTokensPerCall: 16_000,
          runDeadlineSeconds: 600,
          costCap: '2.00',
        },
      },
      {
        profileId: exampleId('a0c0a200', 5),
        name: 'On premises',
        availability: 'Groups',
        groups: named('Security', 'Incident response'),
        version: 1,
        revision: '1',
        isDefault: false,
        settings: {
          description: 'Incident work where prompts must not leave Acme hardware.',
          providerConnectionId: ollama,
          model: 'qwen3-coder:30b',
          tools: [...searchTools, ...securityTools],
          modelCallBudget: 30,
          toolCallsPerResponse: 8,
          outputTokensPerCall: 8_000,
          runDeadlineSeconds: 900,
        },
      },
    ],
  };
}

/** The workspace has spent 78% of its monthly limit; a few people and the Slack app have their own limits. */
function exampleLimits(): BrowserAiLimits {
  const now = new Date(ago(0));
  const monthStart = new Date(Date.UTC(now.getUTCFullYear(), now.getUTCMonth(), 1));
  const resetsAt = new Date(Date.UTC(now.getUTCFullYear(), now.getUTCMonth() + 1, 1));
  return {
    tenantMonthlyLimit: '40000',
    actorMonthlyLimit: '300',
    tenantSpend: '31248.40',
    revision: '12',
    monthStart: monthStart.toISOString(),
    resetsAt: resetsAt.toISOString(),
  };
}

function exampleOverrides(): BrowserAiActorLimit[] {
  const slack = serviceAccounts[2]!;
  return [
    { actorId: priya.actorId, displayName: priya.name, monthlyLimit: '900', serviceAccount: false },
    { actorId: tomasz.actorId, displayName: tomasz.name, monthlyLimit: '600', serviceAccount: false },
    { actorId: aiko.actorId, displayName: aiko.name, monthlyLimit: '600', serviceAccount: false },
    { actorId: rahul.actorId, displayName: rahul.name, monthlyLimit: '150', serviceAccount: false },
    { actorId: lukas.actorId, displayName: lukas.name, monthlyLimit: '0', serviceAccount: false },
    { actorId: slack.actorId, displayName: slack.name, monthlyLimit: '2500', serviceAccount: true },
  ];
}

export const aiSettingsRoutes = (): ExampleRoute[] => [
  get<BrowserAiProvidersData, BrowserAiProvidersResponses>('/web-api/ai/providers', exampleProviders),
  get<BrowserManagedAiProfilesData, BrowserManagedAiProfilesResponses>('/web-api/ai/profiles/managed', exampleProfiles),
  /** The profiles members of the example workspace may use, which run lists filter by. */
  get<BrowserAvailableAiProfilesData, BrowserAvailableAiProfilesResponses>('/web-api/ai/profiles', () => ({
    profiles: exampleProfiles().profiles.map((profile) => ({
      profileId: profile.profileId,
      name: profile.name,
      version: profile.version,
      description: profile.settings.description ?? '',
      model: profile.settings.model,
      tools: profile.settings.tools,
      isDefault: profile.isDefault,
      usable: true,
    })),
  })),
  get<BrowserAiLimitsData, BrowserAiLimitsResponses>('/web-api/ai/limits', exampleLimits),
  get<BrowserAiActorLimitsData, BrowserAiActorLimitsResponses>('/web-api/ai/limits/overrides', () => ({ overrides: exampleOverrides() })),
  get<BrowserAiActorLimitData, BrowserAiActorLimitResponses>('/web-api/ai/limits/overrides/{actorId}', ({ path }) => ({
    actorId: path.actorId,
    monthlyLimit: exampleOverrides().find((x) => x.actorId === path.actorId)?.monthlyLimit ?? null,
  })),
];
