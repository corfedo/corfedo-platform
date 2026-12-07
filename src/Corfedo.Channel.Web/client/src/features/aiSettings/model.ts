import type {
  BrowserAiManagedProfile,
  BrowserAiModelLimits,
  BrowserAiModelPriceTier,
  BrowserAiProfile,
  BrowserAiProvider,
  BrowserAiProviderCredentialType,
  BrowserAiProviderKind,
  BrowserAiProviderProtocol,
  BrowserAiProviderTestFailure,
} from '../../api/generated';
import type { Condition } from '../settings/overview';
import type { MarkName } from '../../components/corfedo/brand/marks';

export const providerKindLabels: Record<BrowserAiProviderKind, string> = {
  Anthropic: 'Anthropic',
  OpenAi: 'OpenAI',
  DeepSeek: 'DeepSeek',
  OpenRouter: 'OpenRouter',
  OpenAiCompatible: 'OpenAI-compatible',
  Bedrock: 'Amazon Bedrock',
  Foundry: 'Microsoft Foundry',
  Gemini: 'Gemini API',
  Vertex: 'Google Vertex AI',
};

export const providerKinds: BrowserAiProviderKind[] = [
  'Anthropic',
  'OpenAi',
  'DeepSeek',
  'OpenRouter',
  'OpenAiCompatible',
  'Bedrock',
  'Foundry',
  'Gemini',
  'Vertex',
];

/**
 * Where each provider type with a fixed address sends requests. An OpenAI-compatible provider takes its own, Amazon Bedrock its Region's,
 * Microsoft Foundry its resource's and Google Vertex AI its location's.
 */
export const providerEndpoints: Record<BrowserAiProviderKind, string | undefined> = {
  Anthropic: 'api.anthropic.com',
  OpenAi: 'api.openai.com',
  DeepSeek: 'api.deepseek.com',
  OpenRouter: 'openrouter.ai',
  OpenAiCompatible: undefined,
  Bedrock: undefined,
  Foundry: undefined,
  Gemini: 'generativelanguage.googleapis.com',
  Vertex: undefined,
};

/** The address a provider's calls go to. */
export function providerEndpoint(provider: BrowserAiProvider) {
  const { openAiCompatible, bedrock, foundry, vertex } = provider.settings;
  if (openAiCompatible) return openAiCompatible.baseUrl;
  if (bedrock) return bedrockEndpoint(bedrock.region);
  if (foundry) return foundryEndpoint(foundry.resource, provider.protocol);
  if (vertex) return vertexEndpoint(vertex.location);
  return providerEndpoints[provider.kind];
}

export const bedrockEndpoint = (region: string) => `bedrock-runtime.${region}.amazonaws.com`;

/** Claude models are served on the resource's Foundry host, the OpenAI protocols on its Azure OpenAI host. */
export const foundryEndpoint = (resource: string, protocol: BrowserAiProviderProtocol) =>
  protocol === 'AnthropicMessages' ? `${resource}.services.ai.azure.com` : `${resource}.openai.azure.com`;

export const vertexEndpoint = (location: string) =>
  location === 'global' ? 'aiplatform.googleapis.com' : `${location}-aiplatform.googleapis.com`;

/**
 * What profiles name on a provider type that lists no models when tested: Microsoft Foundry calls name deployments, which it does not list,
 * and Google Vertex AI does not list the models a project can use.
 */
export const unlistedModels: Partial<Record<BrowserAiProviderKind, { note: string; empty: string; hint: string }>> = {
  Foundry: {
    note: 'Microsoft Foundry does not list deployments, so profiles name them.',
    empty: 'No deployments yet. Add limits or a price for a deployment name.',
    hint: 'Enter the deployment name.',
  },
  Vertex: {
    note: 'Google Vertex AI does not list the models your project can use, so profiles name them.',
    empty: 'No models yet. Add limits or a price for a model ID.',
    hint: 'Enter the model ID from Model Garden.',
  },
};

/** Whether a provider type lists its models when tested. */
export const listsModels = (kind: BrowserAiProviderKind) => !unlistedModels[kind];

/** The kinds of models a provider type serves, one per provider; the first is the default. */
export const providerProtocols: Record<BrowserAiProviderKind, BrowserAiProviderProtocol[]> = {
  Anthropic: ['AnthropicMessages'],
  OpenAi: ['OpenAiResponses'],
  DeepSeek: ['ChatCompletions'],
  OpenRouter: ['ChatCompletions'],
  OpenAiCompatible: ['ChatCompletions'],
  Bedrock: ['AnthropicMessages', 'OpenAiResponses', 'ChatCompletions'],
  Foundry: ['AnthropicMessages', 'OpenAiResponses', 'ChatCompletions'],
  Gemini: ['Gemini'],
  Vertex: ['Gemini', 'AnthropicMessages'],
};

export const protocolLabels: Record<BrowserAiProviderProtocol, { label: string; hint: string }> = {
  AnthropicMessages: { label: 'Claude models', hint: 'Through the Anthropic Messages API.' },
  OpenAiResponses: { label: 'OpenAI GPT models', hint: 'Through the OpenAI Responses API.' },
  ChatCompletions: { label: 'Other models', hint: 'Through Chat Completions, for models such as Mistral, Qwen or DeepSeek.' },
  Gemini: { label: 'Gemini models', hint: 'Through the Gemini API.' },
};

/** The credentials a provider type accepts; the first is the default. */
export const providerCredentialTypes: Record<BrowserAiProviderKind, BrowserAiProviderCredentialType[]> = {
  Anthropic: ['ApiKey'],
  OpenAi: ['ApiKey'],
  DeepSeek: ['ApiKey'],
  OpenRouter: ['ApiKey'],
  OpenAiCompatible: ['ApiKey'],
  Bedrock: ['ApiKey', 'AwsAccessKey'],
  Foundry: ['ApiKey', 'AzureServicePrincipal'],
  Gemini: ['ApiKey'],
  Vertex: ['GoogleServiceAccountKey'],
};

export const credentialTypeLabels: Record<BrowserAiProviderCredentialType, string> = {
  ApiKey: 'API key',
  AwsAccessKey: 'AWS access key',
  AzureServicePrincipal: 'Service principal',
  GoogleServiceAccountKey: 'Service account key',
};

/** What the provider's credential is called in actions: its one type in full, such as "API key", or "credential" when it accepts several. */
export const credentialNoun = (kind: BrowserAiProviderKind) => {
  const types = providerCredentialTypes[kind];
  return types.length > 1 ? 'credential' : credentialFull(types[0]);
};

/** The stored credential in a sentence: "key", "access key", "service principal" or "service account key". */
export const credentialShort = (type: BrowserAiProviderCredentialType) =>
  ({
    ApiKey: 'key',
    AwsAccessKey: 'access key',
    AzureServicePrincipal: 'service principal',
    GoogleServiceAccountKey: 'service account key',
  })[type];

/** The stored credential named in full: "API key", or its sentence name. */
export const credentialFull = (type: BrowserAiProviderCredentialType) => (type === 'ApiKey' ? 'API key' : credentialShort(type));

export function testFailureText(failure: BrowserAiProviderTestFailure, credential: BrowserAiProviderCredentialType) {
  return {
    RejectedCredential: `The provider rejected the ${credentialFull(credential)}.`,
    Unreachable: 'The provider could not be reached.',
    Blocked: 'This deployment does not allow calls to this address.',
    RateLimited: 'The provider is limiting requests. Try again later.',
    UnexpectedResponse: 'The provider gave an unexpected answer.',
  }[failure];
}

/** The failure as a few words for the providers list ("Today 10:03 · key rejected"). */
export const testFailureShort: Record<BrowserAiProviderTestFailure, string> = {
  RejectedCredential: 'key rejected',
  Unreachable: 'not reachable',
  Blocked: 'address not allowed',
  RateLimited: 'rate limited',
  UnexpectedResponse: 'unexpected answer',
};

/**
 * One tile of Add provider and its setup page at `/settings/ai/providers/new/<slug>`: the muted line under the title, and where the
 * provider's console creates credentials (an OpenAI-compatible endpoint has no console of its own).
 */
export type ProviderOption = { slug: string; kind: BrowserAiProviderKind; line: string; console?: { href: string; label: string } };

export const providerOptions: ProviderOption[] = [
  {
    slug: 'anthropic',
    kind: 'Anthropic',
    line: 'Claude models',
    console: { href: 'https://console.anthropic.com/settings/keys', label: 'Open API keys in the Anthropic Console' },
  },
  {
    slug: 'openai',
    kind: 'OpenAi',
    line: 'GPT models',
    console: { href: 'https://platform.openai.com/api-keys', label: 'Open API keys on the OpenAI platform' },
  },
  {
    slug: 'deepseek',
    kind: 'DeepSeek',
    line: 'DeepSeek models',
    console: { href: 'https://platform.deepseek.com/api_keys', label: 'Open API keys on the DeepSeek platform' },
  },
  {
    slug: 'openrouter',
    kind: 'OpenRouter',
    line: 'Many providers through one key',
    console: { href: 'https://openrouter.ai/settings/keys', label: 'Open API keys on OpenRouter' },
  },
  { slug: 'openai-compatible', kind: 'OpenAiCompatible', line: 'Your own endpoint, such as vLLM or LiteLLM' },
  {
    slug: 'bedrock',
    kind: 'Bedrock',
    line: 'Claude, GPT and other models in your AWS account',
    console: { href: 'https://console.aws.amazon.com/bedrock/home#/api-keys', label: 'Open API keys in the Amazon Bedrock console' },
  },
  {
    slug: 'foundry',
    kind: 'Foundry',
    line: 'Claude, GPT and other models in your Azure subscription',
    console: { href: 'https://ai.azure.com/', label: 'Open the Microsoft Foundry portal' },
  },
  {
    slug: 'gemini',
    kind: 'Gemini',
    line: 'Gemini models',
    console: { href: 'https://aistudio.google.com/apikey', label: 'Open API keys in Google AI Studio' },
  },
  {
    slug: 'vertex',
    kind: 'Vertex',
    line: 'Gemini and Claude models in your Google Cloud project',
    console: {
      href: 'https://console.cloud.google.com/iam-admin/serviceaccounts',
      label: 'Open service accounts in the Google Cloud console',
    },
  },
];

/** The logo of each provider type; an OpenAI-compatible endpoint has none of its own. */
export const providerMarks: Partial<Record<BrowserAiProviderKind, MarkName>> = {
  Anthropic: 'anthropic',
  OpenAi: 'openai',
  DeepSeek: 'deepseek',
  OpenRouter: 'openrouter',
  Gemini: 'google',
  Bedrock: 'amazon-bedrock',
  Foundry: 'microsoft-foundry',
  Vertex: 'vertex-ai',
};

export const providerOptionSlugs = providerOptions.map((option) => option.slug);

/** The profiles that answer with the provider, the default first. */
export function profilesUsing(profiles: BrowserAiManagedProfile[], providerConnectionId: string): BrowserAiManagedProfile[] {
  return profiles
    .filter((profile) => profile.settings.providerConnectionId === providerConnectionId)
    .sort((a, b) => Number(b.isDefault) - Number(a.isDefault) || a.name.localeCompare(b.name));
}

export type ProviderState = { label: string; tone: 'neutral' | 'warning' | 'success' };

/** A connection's state in lists: disabled, then the last test's outcome. A failed test is a warning; it does not stop runs. */
export function providerState(provider: BrowserAiProvider): ProviderState {
  if (!provider.enabled) return { label: 'Disabled', tone: 'neutral' };
  if (!provider.lastTest) return { label: 'Not tested', tone: 'neutral' };
  return provider.lastTest.failure ? { label: 'Test failed', tone: 'warning' } : { label: 'Working', tone: 'success' };
}

/** Whether the model list predates the last test, which failed. */
export const modelsStale = (provider: BrowserAiProvider) => !!provider.lastTest?.failure && !!provider.modelsListedAt;

export type ModelRow = { model: string; listed: boolean; tiers?: BrowserAiModelPriceTier[]; limits?: BrowserAiModelLimits };

/**
 * The provider's models with their limits and prices: every listed model and every one with limits or a price. Such a model missing from a
 * complete list is marked as not listed; a truncated list says nothing about missing models.
 */
export function modelRows(provider: BrowserAiProvider): ModelRow[] {
  const prices = new Map(provider.prices.map((item) => [item.model, item.tiers]));
  const limits = new Map(provider.limits.map((item) => [item.model, item]));
  const listed = new Set(provider.models);
  const names = [...new Set([...provider.models, ...limits.keys(), ...prices.keys()])].sort();
  return names.map((model) => ({
    model,
    listed: listed.has(model) || provider.modelsTruncated || !provider.modelsListedAt,
    tiers: prices.get(model),
    limits: limits.get(model),
  }));
}

const count = new Intl.NumberFormat('en-US');
/** A whole number with en-US digit grouping, matching amounts, whatever the browser's locale. */
export const formatCount = (value: number | string) => count.format(Number(value));

/** The limits a model runs with when none are set on its provider. */
export const defaultModelLimits = { contextWindow: 128_000, maximumOutputTokens: 8_192 } as const;

/** The default limits as "128,000 tokens of context and replies of up to 8,192 tokens". */
export const defaultLimitsText = `${formatCount(defaultModelLimits.contextWindow)} tokens of context and replies of up to ${formatCount(defaultModelLimits.maximumOutputTokens)} tokens`;

/** One model's limits as "1,000,000 tokens of context · replies up to 128,000 tokens", noting when replies follow a JSON Schema. */
export function limitsText(limits: BrowserAiModelLimits): string {
  const text = `${formatCount(limits.contextWindow)} tokens of context · replies up to ${formatCount(limits.maximumOutputTokens)} tokens`;
  return limits.structuredOutput ? `${text} · JSON Schema replies` : text;
}

/** The models of the list that have no limits on the provider, without duplicates or empty entries. */
export function modelsWithoutLimits(provider: BrowserAiProvider | undefined, models: string[]): string[] {
  if (!provider) return [];
  const known = new Set(provider.limits.map((item) => item.model));
  return [...new Set(models.map((model) => model.trim()).filter((model) => model && !known.has(model)))];
}

export type LimitsDraft = { contextWindow: string; maximumOutputTokens: string; structuredOutput: boolean };

/** The limits as entered, or why they cannot be saved; the bounds match the server's. */
export function parseLimits(model: string, draft: LimitsDraft): BrowserAiModelLimits | string {
  const whole = (text: string) => (/^\d+$/.test(text.trim()) ? Number(text.trim()) : NaN);
  const contextWindow = whole(draft.contextWindow),
    maximumOutputTokens = whole(draft.maximumOutputTokens);
  if (!(contextWindow >= 1_000 && contextWindow <= 10_000_000))
    return 'The context window is a whole number of tokens from 1,000 to 10,000,000.';
  if (!(maximumOutputTokens >= 1 && maximumOutputTokens <= 1_000_000))
    return 'The longest reply is a whole number of tokens from 1 to 1,000,000.';
  if (maximumOutputTokens >= contextWindow) return 'The longest reply must be shorter than the context window.';
  return { model, contextWindow, maximumOutputTokens, structuredOutput: draft.structuredOutput };
}

const money = new Intl.NumberFormat('en-US', { style: 'currency', currency: 'USD', minimumFractionDigits: 2, maximumFractionDigits: 8 });
export const formatMoney = (amount: number | string) => money.format(Number(amount));
const cents = new Intl.NumberFormat('en-US', { style: 'currency', currency: 'USD' });
/** Spend in whole cents; prices and limits keep their fractions through `formatMoney`. */
export const formatSpend = (amount: number | string) => cents.format(Number(amount));

/** One tier as "$1.00 in · $5.00 out per million tokens", with its threshold when it is not the first. */
export function tierText(tier: BrowserAiModelPriceTier): string {
  const rates = `${formatMoney(tier.inputPerMillion)} in · ${formatMoney(tier.outputPerMillion)} out`;
  return Number(tier.fromInputTokens) > 0 ? `From ${formatCount(tier.fromInputTokens)} input tokens: ${rates}` : rates;
}

/**
 * The models profiles select that have no price on their provider; spending limits and cost caps need every one priced. A subagent model
 * counts only while the profile delegates.
 */
export function unpricedModels(profiles: BrowserAiManagedProfile[], providers: BrowserAiProvider[]): { profile: string; model: string }[] {
  const priced = new Set(providers.flatMap((provider) => provider.prices.map((item) => `${provider.providerConnectionId} ${item.model}`)));
  return profiles.flatMap((profile) =>
    [
      ...new Set(
        [profile.settings.model, profile.settings.tools.includes('delegate') ? profile.settings.subagentModel : undefined].filter(
          (model): model is string => !!model,
        ),
      ),
    ]
      .filter((model) => !priced.has(`${profile.settings.providerConnectionId} ${model}`))
      .map((model) => ({ profile: profile.name, model })),
  );
}

const plural = (value: number, one: string, many: string) => `${formatCount(value)} ${value === 1 ? one : many}`;

/**
 * The Overview tile: providers, profiles and the default profile, led by no profile, no usable profile or failed tests. Before a provider
 * exists AI is an optional area that is not set up.
 */
export function aiCondition(providers: BrowserAiProvider[], profiles: BrowserAiManagedProfile[]): Condition {
  if (providers.length === 0) return { summary: 'Not set up · optional', detail: 'Search and coding agents work without it.' };
  const enabled = providers.filter((provider) => provider.enabled);
  const usable = profiles.filter((profile) =>
    enabled.some((provider) => provider.providerConnectionId === profile.settings.providerConnectionId),
  );
  const failing = enabled.filter((provider) => provider.lastTest?.failure).length;
  const fallback = profiles.find((profile) => profile.isDefault);
  return {
    problem:
      profiles.length === 0
        ? 'No profile yet'
        : usable.length === 0
          ? 'No usable profile'
          : failing
            ? `${failing === 1 ? '1 provider’s' : `${formatCount(failing)} providers’`} last test failed`
            : undefined,
    summary: [
      plural(providers.length, 'provider', 'providers'),
      plural(profiles.length, 'profile', 'profiles'),
      fallback && `default ${fallback.name}`,
    ]
      .filter(Boolean)
      .join(' · '),
    detail: providers.length > enabled.length ? `${formatCount(providers.length - enabled.length)} disabled` : undefined,
  };
}

export type AiAvailability = 'ready' | 'none' | 'unusable';

/** Whether the actor can send: no profile at all, profiles that cannot start runs right now, or at least one usable profile. */
export function aiAvailability(profiles: BrowserAiProfile[]): AiAvailability {
  if (profiles.length === 0) return 'none';
  return profiles.some((profile) => profile.usable) ? 'ready' : 'unusable';
}

/**
 * The profile a message is sent with: the one chosen in this conversation (an unavailable one stays chosen, so the composer says so),
 * otherwise the workspace default when the actor may use it and it is usable, otherwise the first usable profile.
 */
export function selectedProfile(profiles: BrowserAiProfile[], chosen?: string): string | undefined {
  if (chosen) return chosen;
  return (profiles.find((profile) => profile.isDefault && profile.usable) ?? profiles.find((profile) => profile.usable) ?? profiles[0])
    ?.profileId;
}

/** Amounts are US dollars written with a decimal point, whatever the browser's locale. */
export const amountFormat = 'Enter US dollars with a decimal point, for example 0.80.';

/**
 * US dollars entered by a person, with an optional leading $ and a decimal point, or null for an empty field; undefined when it is not a
 * non-negative amount. Commas are rejected rather than read as decimal or thousands separators.
 */
export function parseAmount(text: string): number | null | undefined {
  const value = text.trim().replace(/^\$\s*/, '');
  if (!value) return null;
  if (!/^\d+(\.\d{1,8})?$/.test(value)) return undefined;
  return Number(value);
}
