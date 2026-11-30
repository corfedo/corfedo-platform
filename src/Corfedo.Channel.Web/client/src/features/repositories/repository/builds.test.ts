import { describe, expect, it } from 'vitest';
import type { BrowserIndexBuildEntry } from '../../../api/generated';
import { buildDuration, buildOrigin, buildState } from './builds';

const build = (values: Partial<BrowserIndexBuildEntry>): BrowserIndexBuildEntry => ({
  buildId: 'b',
  origin: 'Manual',
  refSelector: 'HEAD',
  pinnedCommit: 'a'.repeat(40),
  status: 'Accepted',
  published: false,
  requestedAt: '2026-10-25T10:00:00Z',
  attempts: 1,
  diagnostics: [],
  ...values,
});

describe('repository builds', () => {
  it('names each origin, with a fallback when the name is not known', () => {
    expect(buildOrigin(build({ requestedByName: 'Ada' }))).toBe('Requested by Ada');
    expect(buildOrigin(build({}))).toBe('Requested by a member');
    expect(buildOrigin(build({ origin: 'AutomaticFirstBuild', ruleName: 'Platform' }))).toBe('First index by rule Platform');
    expect(buildOrigin(build({ origin: 'ChangeCheck' }))).toBe('New commit found by a change check');
    expect(buildOrigin(build({ origin: 'InputsChanged' }))).toBe('Settings changed');
  });

  it('shows a published build as Searchable whatever its status', () => {
    expect(buildState(build({ published: true })).label).toBe('Searchable');
    expect(buildState(build({})).label).toBe('Indexed');
    expect(buildState(build({ status: 'Superseded' })).label).toBe('Replaced');
    expect(buildState(build({ status: 'Unneeded' })).label).toBe('Not needed');
  });

  it('formats the duration only for builds that started and ended', () => {
    expect(buildDuration(build({}))).toBeUndefined();
    expect(buildDuration(build({ startedAt: '2026-10-25T10:00:00Z', finishedAt: '2026-10-25T10:00:42Z' }))).toBe('42 s');
    expect(buildDuration(build({ startedAt: '2026-10-25T10:00:00Z', finishedAt: '2026-10-25T10:02:05Z' }))).toBe('2 min 5 s');
    expect(buildDuration(build({ startedAt: '2026-10-25T10:00:00Z', finishedAt: '2026-10-25T12:00:00Z' }))).toBe('2 h');
  });
});
