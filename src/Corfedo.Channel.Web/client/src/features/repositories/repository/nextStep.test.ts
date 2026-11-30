import { describe, expect, it } from 'vitest';
import type { BrowserRepository } from '../../../api/generated';
import { nextStep } from './nextStep';

type State = Pick<BrowserRepository, 'status' | 'build' | 'indexingEnabled' | 'failedAtLatestCommit'>;
const repository = (values: Partial<State>): State => ({
  status: 'Searchable',
  indexingEnabled: true,
  failedAtLatestCommit: false,
  ...values,
});

describe('repository next step', () => {
  it('states nothing for a searchable repository with a usable source', () => {
    expect(nextStep(repository({}), true)).toBeUndefined();
    expect(nextStep(repository({}), undefined)).toBeUndefined();
  });

  it('puts turned-off indexing and a missing source before builds and failures', () => {
    expect(nextStep(repository({ status: 'Searchable', indexingEnabled: false }), false)).toEqual({ kind: 'paused' });
    expect(nextStep(repository({ status: 'Failed', build: { state: 'Failed' }, failedAtLatestCommit: true }), false)).toEqual({
      kind: 'noSource',
    });
    expect(nextStep(repository({ status: 'Indexing', build: { state: 'InProgress' } }), false)).toEqual({ kind: 'noSource' });
  });

  it('lets a preparing build replace an earlier failure', () => {
    expect(nextStep(repository({ build: { state: 'InProgress', phase: 'Fetching' } }), true, { status: 'Running' })).toEqual({
      kind: 'preparing',
    });
  });

  it('names the failure of the current build only, of a first index and of an update alike', () => {
    expect(
      nextStep(repository({ status: 'Failed', build: { state: 'Failed' }, failedAtLatestCommit: true }), true, {
        status: 'Failed',
        failure: 'Fetch',
      }),
    ).toEqual({ kind: 'failed', atLatestCommit: true, failure: 'Fetch' });
    expect(nextStep(repository({ build: { state: 'Failed' } }), undefined, { status: 'Accepted' })).toEqual({
      kind: 'failed',
      atLatestCommit: false,
      failure: undefined,
    });
  });

  it('states an index that search cannot reach', () => {
    expect(nextStep(repository({ status: 'Unavailable' }), true)).toEqual({ kind: 'unavailable' });
  });

  it('asks for the first index of a never indexed repository', () => {
    expect(nextStep(repository({ status: 'NotIndexed' }), true)).toEqual({ kind: 'notIndexed' });
  });
});
