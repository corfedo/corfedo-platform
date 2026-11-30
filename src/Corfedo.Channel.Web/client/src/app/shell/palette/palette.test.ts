import { describe, expect, it } from 'vitest';
import { askedQuestion, lookupLength, lookupText, matches, paletteItems, parsePalette } from './items';
import { settingsGroups } from '../../../features/settings/sections';
import { focusesPrimaryInput, opensPalette, typing } from './shortcuts';

const recent = Array.from({ length: 8 }, (_, index) => ({ conversationId: `c${index}`, title: `Thread ${index}` }));
const none = { recent: [], repositories: [], conversations: [] };

describe('palette items', () => {
  it('shows Ask Corfedo AI, five recent conversations, the main pages and the search tips before typing', () => {
    const items = paletteItems({ text: '  ', settings: [], ...none, recent, securityReadable: true });
    expect(items.map((item) => `${item.group}:${item.label}`)).toEqual([
      'Actions:Ask Corfedo AI',
      ...recent.slice(0, 5).map((item) => `Recent conversations:${item.title}`),
      'Pages:Code search',
      'Pages:Repositories',
      'Pages:Security',
      'Pages:Conversations',
      'Pages:Connect',
      'Search tips:ask:',
      'Search tips:repo:',
      'Search tips:sym:',
      'Search tips:cve:',
    ]);
    expect(items.at(-1)).toMatchObject({ kind: 'tip', prefix: 'cve:' });
  });

  it('lists the cve: tip and narrows to advisories only for an actor who may read security data', () => {
    const tips = (securityReadable: boolean) =>
      paletteItems({ text: '', settings: [], ...none, securityReadable })
        .filter((item) => item.kind === 'tip')
        .map((item) => item.label);
    expect(tips(false)).toEqual(['ask:', 'repo:', 'sym:']);
    const advisories = [{ displayId: 'GHSA-1234', matchedToken: 'CVE-2026-1', title: 'Prototype pollution' }];
    expect(paletteItems({ text: 'cve:CVE-2026', settings: [], ...none, advisories, securityReadable: true })).toEqual([
      {
        key: 'advisory:GHSA-1234',
        group: 'Advisories',
        label: 'GHSA-1234 (CVE-2026-1)',
        detail: 'Prototype pollution',
        kind: 'advisory',
        target: { to: '/security/advisories/$advisoryId', params: { advisoryId: 'GHSA-1234' } },
      },
    ]);
    expect(paletteItems({ text: 'cve:CVE-2026', settings: [], ...none, advisories, securityReadable: false })[0]).toMatchObject({
      kind: 'search',
      target: { search: { q: 'cve:CVE-2026' } },
    });
  });

  it('narrows to asking, repositories or a symbol search after ask:, repo: and sym:', () => {
    const repositories = [{ repositoryId: '7', name: 'github.com/acme/billing' }];
    const conversations = [{ conversationId: 'c9', title: 'billing' }];
    expect(paletteItems({ text: 'Ask: where is billing?', settings: [], recent: [], repositories, conversations })).toEqual([
      { key: 'action:ask', group: 'Actions', label: 'Ask Corfedo “where is billing?”', kind: 'ask', question: 'where is billing?' },
    ]);
    expect(paletteItems({ text: 'repo: bill', settings: [], recent: [], repositories, conversations }).map((item) => item.label)).toEqual([
      'github.com/acme/billing',
    ]);
    expect(paletteItems({ text: 'sym:Invoice', settings: [], ...none })).toEqual([
      {
        key: 'action:symbol',
        group: 'Actions',
        label: 'Search symbols for “Invoice”',
        kind: 'symbol',
        target: { to: '/search', search: { q: 'sym:Invoice' } },
      },
    ]);
    expect(paletteItems({ text: 'ask:  ', settings: [], ...none })).toEqual([]);
  });

  it('parses a prefix, looks up the text after it and asks the text without an ask: prefix', () => {
    expect(parsePalette('  REPO:  acme ')).toEqual({ prefix: 'repo', rest: 'acme' });
    expect(parsePalette('repos: acme')).toEqual({ rest: 'repos: acme' });
    expect(lookupText('repo: acme')).toBe('acme');
    expect(askedQuestion('ask: who calls Evaluate?')).toBe('who calls Evaluate?');
    expect(askedQuestion(' sym:Evaluate ')).toBe('sym:Evaluate');
    expect(askedQuestion('   ')).toBe('');
  });

  it('groups actions, matching pages, repositories and conversations in order while typing', () => {
    const items = paletteItems({
      text: 'sec',
      settings: [],
      recent,
      repositories: [{ repositoryId: '7', name: 'github.com/acme/secrets' }],
      conversations: [{ conversationId: 'c9', title: 'Secret rotation' }],
    });
    expect(items.map((item) => `${item.group}:${item.label}`)).toEqual([
      'Actions:Search code for “sec”',
      'Pages:Security',
      'Pages:Packages',
      'Repositories:github.com/acme/secrets',
      'Conversations:Secret rotation',
    ]);
    expect(items[0]).toMatchObject({ target: { to: '/search', search: { q: 'sec' } } });
    expect(items[3]).toMatchObject({ target: { to: '/repositories/$repository', params: { repository: 'acme/secrets' } } });
  });

  it('offers Copy setup prompt for your agent, when the workspace admits an MCP client, as an action matching its label or Connect', () => {
    const offered = (text: string, setupPrompt: boolean) =>
      paletteItems({ text, settings: [], setupPrompt, ...none }).find((entry) => entry.key === 'action:setup-prompt');
    for (const text of ['setup prompt', 'agent', 'connect'])
      expect(offered(text, true)).toMatchObject({ group: 'Actions', label: 'Copy setup prompt for your agent', kind: 'copy-setup-prompt' });
    expect(offered('repositories', true)).toBeUndefined();
    expect(offered('setup prompt', false)).toBeUndefined();
  });

  it('offers the settings sections the actor may manage, found by label, group or the words of their settings', () => {
    const labels = (text: string, permissions: string[]) =>
      paletteItems({ text, settings: settingsGroups(permissions), ...none }).map((item) => item.label);
    expect(labels('settings', [])).toEqual(['Search code for “settings”']);
    expect(labels('settings', ['MembersRead', 'SourcesRead'])).toEqual([
      'Search code for “settings”',
      'Settings',
      'Members',
      'Sources',
      'Repositories',
    ]);
    expect(labels('slug', ['SettingsWrite'])).toEqual(['Search code for “slug”', 'General']);
    expect(labels('okta', ['SignInRead'])).toEqual(['Search code for “okta”', 'Sign-in']);
    expect(labels('budget', ['AiManage'])).toEqual(['Search code for “budget”', 'Spending limits']);
    expect(labels('governance', ['ClientApplicationsRead'])).toEqual(['Search code for “governance”', 'Client access', 'Network access']);
    expect(paletteItems({ text: 'slug', settings: settingsGroups(['SettingsWrite']), ...none })[1]).toMatchObject({
      group: 'Settings',
      detail: 'Workspace',
      kind: 'settings',
      target: { to: '/settings/workspace' },
    });
  });

  it('lists the usual entries before typing inside Settings and leads with the matching settings sections while typing', () => {
    const settings = settingsGroups(['MembersRead', 'AiManage']);
    const before = paletteItems({ text: '', settings, inSettings: true, ...none, recent }).map((item) => `${item.group}:${item.label}`);
    expect(before.slice(0, 2)).toEqual(['Actions:Ask Corfedo AI', 'Recent conversations:Thread 0']);
    expect(before.some((item) => item.startsWith('Settings:') || item === 'Pages:Settings')).toBe(false);
    expect(
      paletteItems({ text: 'pro', settings: settingsGroups(['SignInRead', 'AiManage']), inSettings: true, ...none })
        .map((item) => item.label)
        .slice(0, 3),
    ).toEqual(['Providers', 'Profiles', 'Sign-in']);
    expect(paletteItems({ text: 'pro', settings, ...none }).map((item) => item.label)[0]).toBe('Search code for “pro”');
  });

  it('narrows lookup results of earlier text to names and titles containing the typed text', () => {
    const items = paletteItems({
      text: 'Pricing',
      settings: [],
      recent: [],
      repositories: [
        { repositoryId: '1', name: 'github.com/acme/pricing-core' },
        { repositoryId: '2', name: 'github.com/acme/billing' },
      ],
      conversations: Array.from({ length: 7 }, (_, index) => ({ conversationId: `p${index}`, title: `pricing ${index}` })),
    });
    expect(items.filter((item) => item.group === 'Repositories').map((item) => item.label)).toEqual(['github.com/acme/pricing-core']);
    expect(items.filter((item) => item.group === 'Conversations')).toHaveLength(5);
  });

  it('matches every word in the label or detail, ignoring case, and bounds the lookup text', () => {
    expect(matches('conn mcp', 'MCP', 'Connect')).toBe(true);
    expect(matches('conn sdk', 'MCP', 'Connect')).toBe(false);
    expect(lookupText(`  ${'x'.repeat(300)}  `)).toHaveLength(lookupLength);
  });
});

describe('palette shortcuts', () => {
  // Elements by what `closest` finds: a text field, the code editor or neither.
  const element = (fields: string[]) =>
    ({ closest: (selector: string) => (fields.some((field) => selector.includes(field)) ? {} : null) }) as unknown as EventTarget;
  const field = element(['textarea']),
    page = element([]);
  const key = (init: Partial<KeyboardEvent>, target = page) => ({
    key: '',
    keyCode: 0,
    isComposing: false,
    altKey: false,
    ctrlKey: false,
    metaKey: false,
    shiftKey: false,
    defaultPrevented: false,
    target,
    ...init,
  });

  it('opens the palette with ⌘ K on Apple platforms and Ctrl K elsewhere, also from a text field, never while composing', () => {
    expect(opensPalette(key({ key: 'k', metaKey: true }, field), true)).toBe(true);
    expect(opensPalette(key({ key: 'K', ctrlKey: true }), false)).toBe(true);
    expect(opensPalette(key({ key: 'k', ctrlKey: true }), true)).toBe(false);
    expect(opensPalette(key({ key: 'k', metaKey: true, shiftKey: true }), true)).toBe(false);
    expect(opensPalette(key({ key: 'k', metaKey: true, isComposing: true }), true)).toBe(false);
    expect(opensPalette(key({ key: 'k', metaKey: true, keyCode: 229 }), true)).toBe(false);
  });

  it('focuses the primary input with / outside text fields only', () => {
    expect(focusesPrimaryInput(key({ key: '/' }))).toBe(true);
    expect(focusesPrimaryInput(key({ key: '/' }, field))).toBe(false);
    expect(focusesPrimaryInput(key({ key: '/' }, element(['.cm-editor'])))).toBe(false);
    expect(focusesPrimaryInput(key({ key: '/', isComposing: true }))).toBe(false);
    expect(focusesPrimaryInput(key({ key: '/', ctrlKey: true }))).toBe(false);
    expect(focusesPrimaryInput(key({ key: '/', defaultPrevented: true }))).toBe(false);
    expect(typing(null)).toBe(false);
  });
});
