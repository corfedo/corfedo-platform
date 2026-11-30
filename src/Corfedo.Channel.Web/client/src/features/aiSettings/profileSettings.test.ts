import { describe, expect, it } from 'vitest';
import type { BrowserAiManagedProfile, BrowserAiProvider } from '../../api/generated';
import { profileTools } from '../ai/tools';
import { draftOf, scriptsWithoutTools, settingsOf, shownNumbers, toolAreas, withTool, type ProfileDraft } from './profileSettings';

const providers = [
  { providerConnectionId: 'off', enabled: false },
  { providerConnectionId: 'on', enabled: true },
] as BrowserAiProvider[];
const profile = (settings: Partial<BrowserAiManagedProfile['settings']> = {}): BrowserAiManagedProfile => ({
  profileId: 'p',
  name: 'Deep review',
  availability: 'AllMembers',
  groups: [],
  version: 3,
  revision: '7',
  isDefault: false,
  settings: {
    description: 'Reviews',
    providerConnectionId: 'on',
    model: 'claude-opus-5-5',
    subagentModel: 'claude-haiku-5-5',
    instructions: 'Cite files.',
    tools: ['search_code', 'delegate'],
    modelCallBudget: 40,
    toolCallsPerResponse: 16,
    scriptCallsPerRun: 5000,
    outputTokensPerCall: 8192,
    runDeadlineSeconds: 900,
    maximumSubagentDepth: 2,
    maximumSubagentFanOut: 4,
    contextThresholdPercent: 50,
    costCap: 2.5,
    ...settings,
  },
});
const edit = (patch: Partial<ProfileDraft>) => ({ ...draftOf(profile(), providers), ...patch });

describe('profile settings', () => {
  it('offers every profile tool in one place: an area or a switch', () => {
    const placed = [...toolAreas.flatMap((area) => area.tools), 'run_script', 'files', 'delegate'];
    expect([...placed].sort()).toEqual(profileTools.map((tool) => tool.name).sort());
  });

  it('keeps the run order when a tool changes', () => {
    expect(withTool(['delegate', 'search_code'], 'read_file', true)).toEqual(['search_code', 'read_file', 'delegate']);
    expect(withTool(['search_code', 'delegate'], 'delegate', false)).toEqual(['search_code']);
  });

  it('warns about scripts only when no area tool is chosen', () => {
    expect(scriptsWithoutTools(['run_script', 'files'])).toBe(true);
    expect(scriptsWithoutTools(['run_script', 'find_package'])).toBe(false);
    expect(scriptsWithoutTools(['search_code'])).toBe(false);
  });

  it('starts a new profile with the first enabled provider, every tool and the default limits', () => {
    const draft = draftOf(undefined, providers);
    expect([draft.providerConnectionId, draft.tools.length, draft.numbers.runDeadlineSeconds, draft.costCap]).toEqual([
      'on',
      profileTools.length,
      '15',
      '',
    ]);
  });

  it('saves the settings it was loaded with, and the time limit edited in minutes', () => {
    expect(settingsOf(draftOf(profile(), providers))).toEqual(profile().settings);
    const draft = draftOf(profile(), providers);
    expect(settingsOf({ ...draft, numbers: { ...draft.numbers, runDeadlineSeconds: '20' } })).toMatchObject({ runDeadlineSeconds: 1200 });
  });

  it('checks only the entries a switched-on section shows', () => {
    const numbers = { ...draftOf(profile(), providers).numbers, maximumSubagentDepth: '0', scriptCallsPerRun: 'x' };
    expect(shownNumbers(['delegate'])).not.toContain('scriptCallsPerRun');
    expect(settingsOf(edit({ numbers }))).toBe('Depth is a whole number from 1 to 3.');
    expect(settingsOf(edit({ numbers, tools: ['search_code'] }))).toMatchObject({ maximumSubagentDepth: 2, scriptCallsPerRun: 5000 });
    expect(settingsOf(edit({ subagentModel: 'claude haiku' }))).toBe('Enter the subagent model ID without spaces.');
    expect(settingsOf(edit({ subagentModel: 'claude haiku', tools: [] }))).toMatchObject({ subagentModel: undefined });
  });

  it('reports the first problem with the entries', () => {
    expect(settingsOf(edit({ name: ' ' }))).toBe('Enter a name.');
    expect(settingsOf(edit({ model: 'claude opus' }))).toBe('Enter the model ID without spaces.');
    expect(settingsOf(edit({ costCap: '2,50' }))).toBe(
      'Cost cap: Enter US dollars with a decimal point, for example 0.80. Leave it empty for no cap.',
    );
    expect(settingsOf(edit({ availability: 'Groups' }))).toBe('Choose at least one group, or make the profile available to all members.');
  });
});
