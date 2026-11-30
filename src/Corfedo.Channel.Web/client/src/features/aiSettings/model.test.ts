import { describe, expect, it } from 'vitest';
import type { BrowserAiManagedProfile, BrowserAiProfile, BrowserAiProvider } from '../../api/generated';
import {
  aiAvailability,
  aiCondition,
  credentialNoun,
  limitsText,
  listsModels,
  modelRows,
  modelsWithoutLimits,
  parseAmount,
  parseLimits,
  providerEndpoint,
  providerState,
  selectedProfile,
  testFailureText,
  tierText,
  unpricedModels,
} from './model';
import { credentialInput, emptyCredential, serviceAccountKey } from './CredentialFields';

const provider = (patch: Partial<BrowserAiProvider> = {}): BrowserAiProvider => ({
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
  ...patch,
});
const managed = (patch: Partial<BrowserAiManagedProfile['settings']> = {}, name = 'Helper'): BrowserAiManagedProfile => ({
  profileId: name,
  name,
  availability: 'AllMembers',
  groups: [],
  version: 1,
  revision: '1',
  isDefault: false,
  settings: { description: '', providerConnectionId: 'p1', model: 'claude-haiku-5-5', tools: [], ...patch },
});
const available = (profileId: string, patch: Partial<BrowserAiProfile> = {}): BrowserAiProfile => ({
  profileId,
  name: profileId,
  version: 1,
  description: '',
  model: 'm',
  tools: [],
  isDefault: false,
  usable: true,
  ...patch,
});

describe('providers', () => {
  it('shows the address calls go to and names the credential by what the provider accepts', () => {
    expect(providerEndpoint(provider())).toBe('api.anthropic.com');
    expect(providerEndpoint(provider({ kind: 'Bedrock', settings: { bedrock: { region: 'eu-west-1' } } }))).toBe(
      'bedrock-runtime.eu-west-1.amazonaws.com',
    );
    expect([credentialNoun('Anthropic'), credentialNoun('Bedrock')]).toEqual(['API key', 'credential']);
    expect(testFailureText('RejectedCredential', 'AwsAccessKey')).toBe('The provider rejected the access key.');
    const foundry = provider({
      kind: 'Foundry',
      settings: { foundry: { resource: 'contoso-ai' } },
      credentialType: 'AzureServicePrincipal',
    });
    expect(providerEndpoint(foundry)).toBe('contoso-ai.services.ai.azure.com');
    expect(providerEndpoint({ ...foundry, protocol: 'OpenAiResponses' })).toBe('contoso-ai.openai.azure.com');
    expect(testFailureText('RejectedCredential', 'AzureServicePrincipal')).toBe('The provider rejected the service principal.');
    const gemini = provider({ kind: 'Gemini', protocol: 'Gemini' });
    expect([providerEndpoint(gemini), credentialNoun('Gemini'), listsModels('Gemini')]).toEqual([
      'generativelanguage.googleapis.com',
      'API key',
      true,
    ]);
    const vertex = provider({
      kind: 'Vertex',
      protocol: 'Gemini',
      settings: { vertex: { projectId: 'my-project', location: 'europe-west4' } },
      credentialType: 'GoogleServiceAccountKey',
    });
    expect([
      providerEndpoint(vertex),
      credentialNoun('Vertex'),
      listsModels('Vertex'),
      testFailureText('RejectedCredential', 'GoogleServiceAccountKey'),
    ]).toEqual(['europe-west4-aiplatform.googleapis.com', 'service account key', false, 'The provider rejected the service account key.']);
    expect(providerEndpoint({ ...vertex, settings: { vertex: { projectId: 'my-project', location: 'global' } } })).toBe(
      'aiplatform.googleapis.com',
    );
  });

  it('takes a service account key from its JSON key file', () => {
    const file = {
      type: 'service_account',
      project_id: 'my-project',
      private_key_id: 'abc123',
      private_key: '-----BEGIN PRIVATE KEY-----\n…',
      client_email: 'corfedo@my-project.iam.gserviceaccount.com',
      client_id: '1',
    };
    const draft = { ...emptyCredential('Vertex'), keyFile: JSON.stringify(file) };
    expect(serviceAccountKey(draft.keyFile)?.projectId).toBe('my-project');
    expect(credentialInput(draft)).toEqual({
      googleServiceAccountKey: {
        clientEmail: 'corfedo@my-project.iam.gserviceaccount.com',
        privateKeyId: 'abc123',
        privateKey: '-----BEGIN PRIVATE KEY-----\n…',
      },
    });
    expect(credentialInput({ ...draft, keyFile: JSON.stringify({ ...file, type: 'authorized_user' }) })).toBeUndefined();
    expect(credentialInput({ ...draft, keyFile: 'not json' })).toBeUndefined();
  });

  it('marks no deployment of a provider that does not list its models as not listed', () => {
    const foundry = provider({
      kind: 'Foundry',
      settings: { foundry: { resource: 'contoso-ai' } },
      lastTest: { testedAt: '2026-10-31T10:00:00Z' },
      limits: [{ model: 'my-gpt', contextWindow: 128_000, maximumOutputTokens: 8_192, structuredOutput: false }],
    });
    expect(listsModels('Foundry')).toBe(false);
    expect(modelRows(foundry).map((row) => [row.model, row.listed])).toEqual([['my-gpt', true]]);
  });

  it('sends a credential only once every field of its type is entered', () => {
    const draft = {
      type: 'AwsAccessKey' as const,
      key: 'kept',
      accessKeyId: ' AKIAEXAMPLE ',
      secretAccessKey: '',
      tenantId: '',
      clientId: '',
      clientSecret: '',
      keyFile: '',
    };
    expect(credentialInput(draft)).toBeUndefined();
    expect(credentialInput({ ...draft, secretAccessKey: 'secret' })).toEqual({
      awsAccessKey: { accessKeyId: 'AKIAEXAMPLE', secretAccessKey: 'secret' },
    });
    expect(credentialInput({ ...draft, type: 'ApiKey' })).toEqual({ apiKey: { key: 'kept' } });
    const principal = { ...draft, type: 'AzureServicePrincipal' as const, tenantId: ' t ', clientId: 'c', clientSecret: '' };
    expect(credentialInput(principal)).toBeUndefined();
    expect(credentialInput({ ...principal, clientSecret: 's' })).toEqual({
      azureServicePrincipal: { tenantId: 't', clientId: 'c', clientSecret: 's' },
    });
  });

  it('shows disabled before the last test, and a failed test as a warning', () => {
    expect(
      providerState(provider({ enabled: false, lastTest: { testedAt: '2026-10-24T10:00:00Z', failure: 'RejectedCredential' } })).label,
    ).toBe('Disabled');
    expect(providerState(provider())).toEqual({ label: 'Not tested', tone: 'neutral' });
    expect(providerState(provider({ lastTest: { testedAt: '2026-10-24T10:00:00Z', failure: 'Unreachable' } })).tone).toBe('warning');
    expect(providerState(provider({ lastTest: { testedAt: '2026-10-24T10:00:00Z' } })).label).toBe('Working');
  });

  it('marks priced models missing from a complete list, never from a truncated one', () => {
    const priced = {
      prices: [{ model: 'old', tiers: [{ fromInputTokens: 0, inputPerMillion: 1, outputPerMillion: 2 }] }],
      models: ['new'],
      modelsListedAt: '2026-10-24T10:00:00Z',
    };
    expect(modelRows(provider(priced)).map((row) => [row.model, row.listed, !!row.tiers])).toEqual([
      ['new', true, false],
      ['old', false, true],
    ]);
    expect(modelRows(provider({ ...priced, modelsTruncated: true })).every((row) => row.listed)).toBe(true);
    expect(modelRows(provider({ prices: priced.prices })).every((row) => row.listed)).toBe(true);
  });

  it('lists models with limits beside priced and listed ones', () => {
    const limits = { model: 'anthropic/claude-haiku-5-5', contextWindow: 1_000_000, maximumOutputTokens: 128_000, structuredOutput: true };
    const rows = modelRows(provider({ limits: [limits], models: ['new'], modelsListedAt: '2026-10-24T10:00:00Z' }));
    expect(rows.map((row) => [row.model, row.listed, row.limits?.contextWindow])).toEqual([
      ['anthropic/claude-haiku-5-5', false, 1_000_000],
      ['new', true, undefined],
    ]);
    expect(limitsText(limits)).toBe('1,000,000 tokens of context · replies up to 128,000 tokens · JSON Schema replies');
  });

  it('names the profile models whose limits the provider does not have', () => {
    const limited = provider({ limits: [{ model: 'claude-haiku-5-5', contextWindow: 200_000, maximumOutputTokens: 64_000 }] });
    expect(modelsWithoutLimits(limited, ['claude-haiku-5-5', ' claude-opus-5-5 ', '', 'claude-opus-5-5'])).toEqual(['claude-opus-5-5']);
    expect(modelsWithoutLimits(undefined, ['claude-opus-5-5'])).toEqual([]);
  });

  it('accepts limits within the server bounds with a reply shorter than the context window', () => {
    const draft = { contextWindow: '200000', maximumOutputTokens: '64000', structuredOutput: false };
    expect(parseLimits('m', draft)).toEqual({ model: 'm', contextWindow: 200_000, maximumOutputTokens: 64_000, structuredOutput: false });
    for (const patch of [
      { contextWindow: '999' },
      { contextWindow: '200,000' },
      { maximumOutputTokens: '0' },
      { maximumOutputTokens: '200000' },
    ])
      expect(typeof parseLimits('m', { ...draft, ...patch })).toBe('string');
  });

  it('groups token thresholds as en-US whatever the browser locale', () => {
    const toLocaleString = Number.prototype.toLocaleString;
    Number.prototype.toLocaleString = function () {
      return 'local';
    };
    try {
      expect(tierText({ fromInputTokens: 200_000, inputPerMillion: 2, outputPerMillion: 8 })).toBe(
        'From 200,000 input tokens: $2.00 in · $8.00 out',
      );
    } finally {
      Number.prototype.toLocaleString = toLocaleString;
    }
  });
});

describe('spending limits', () => {
  it('lists profile models without a price on their provider, the subagent model only while the profile delegates', () => {
    const providers = [
      provider({ prices: [{ model: 'claude-haiku-5-5', tiers: [{ fromInputTokens: 0, inputPerMillion: 1, outputPerMillion: 5 }] }] }),
    ];
    expect(unpricedModels([managed({ subagentModel: 'claude-opus-5-5', tools: ['delegate'] })], providers)).toEqual([
      { profile: 'Helper', model: 'claude-opus-5-5' },
    ]);
    expect(unpricedModels([managed({ subagentModel: 'claude-opus-5-5', tools: ['search_code'] })], providers)).toEqual([]);
  });

  it('parses US dollars with a decimal point and at most eight decimals', () => {
    expect([parseAmount(''), parseAmount('12.5'), parseAmount('-1'), parseAmount('1.123456789')]).toEqual([
      null,
      12.5,
      undefined,
      undefined,
    ]);
    expect([parseAmount('0,80'), parseAmount('$ 3'), parseAmount('1,000')]).toEqual([undefined, 3, undefined]);
  });
});

describe('availability', () => {
  it('leads with a missing provider or profile', () => {
    expect(aiCondition([], [])).toEqual({ summary: 'Not set up · optional', detail: 'Search and coding agents work without it.' });
    expect(aiCondition([provider()], []).problem).toBe('No profile yet');
    expect(aiCondition([provider({ enabled: false })], [managed()]).problem).toBe('No usable profile');
    expect(aiCondition([provider()], [{ ...managed(), isDefault: true }])).toEqual({
      problem: undefined,
      summary: '1 provider · 1 profile · default Helper',
      detail: undefined,
    });
    expect(
      aiCondition([provider({ lastTest: { testedAt: '2026-10-24T10:00:00Z', failure: 'RejectedCredential' } })], [managed()]).problem,
    ).toBe('1 provider’s last test failed');
  });

  it('tells no profile apart from profiles that cannot run', () => {
    expect([aiAvailability([]), aiAvailability([available('a', { usable: false })]), aiAvailability([available('a')])]).toEqual([
      'none',
      'unusable',
      'ready',
    ]);
  });

  it('keeps the conversation choice, then prefers a usable default, then the first usable profile', () => {
    const profiles = [available('a', { usable: false }), available('b'), available('c', { isDefault: true })];
    expect(selectedProfile(profiles, 'gone')).toBe('gone');
    expect(selectedProfile(profiles)).toBe('c');
    expect(selectedProfile([available('a', { usable: false, isDefault: true }), available('b')])).toBe('b');
    expect(selectedProfile([])).toBeUndefined();
  });
});
