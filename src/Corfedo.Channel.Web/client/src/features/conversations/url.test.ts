import { describe, expect, it } from 'vitest';
import { decodePreview, previewToken, type PreviewTarget } from '../search/url';
import { advisoryToken, findingToken } from '../security/model';
import { fileOf, fileToken, sourceFilter, sourcesRunOf, sourcesToken, threadSearch, threadsSearch } from './url';

describe('thread URL state', () => {
  it('keeps a preview token only when it decodes to a target', () => {
    const token = previewToken({ kind: 'source', repositoryId: '1041', path: 'src/claims.rs', lines: [40, 58] });
    expect(threadSearch({ preview: token })).toEqual({ preview: token });
    for (const preview of [
      'source:e1',
      'source.not-base64!',
      previewToken({ kind: 'source', repositoryId: 'x', path: 'a' }),
      42,
      undefined,
    ])
      expect(threadSearch({ preview })).toEqual({ preview: undefined });
  });

  it('keeps an advisory, a finding or the Sources list of a run', () => {
    const run = '0f8e6a52-3c1d-4b7a-9e2f-5d6c7b8a9e01';
    for (const preview of [
      advisoryToken('GHSA-f67m-9j94-qv9j'),
      findingToken({ repositoryId: '1041', findingId: '193' }),
      sourcesToken(run),
    ])
      expect(threadSearch({ preview })).toEqual({ preview });
    expect(sourcesRunOf(sourcesToken(run))).toBe(run);
    for (const preview of ['advisory.', 'advisory.a b', 'finding.e30', 'sources.42', `sources.${run}x`])
      expect(threadSearch({ preview })).toEqual({ preview: undefined });
  });

  it('keeps a file version and the Files view', () => {
    const preview = fileToken({ path: 'reports/Ünïcode report.md', version: 3 });
    expect(fileOf(preview)).toEqual({ path: 'reports/Ünïcode report.md', version: 3 });
    expect(threadSearch({ preview, tab: 'files' })).toEqual({ preview, tab: 'files' });
    expect(threadSearch({ tab: 'other' })).toEqual({});
    for (const token of ['file.', 'file.e30', fileToken({ path: 'a.md', version: 0 }), fileToken({ path: '', version: 1 })])
      expect(threadSearch({ preview: token })).toEqual({});
  });

  it('carries the cited commit in a source token and still decodes tokens without one', () => {
    const commit = '1f3a9c2e8b7d6a5f4e3d2c1b0a9f8e7d6c5b4a39';
    const pinned: PreviewTarget = { kind: 'source', repositoryId: '1041', path: 'src/claims.rs', lines: [40, 58], commit };
    expect(decodePreview(previewToken(pinned))).toEqual(pinned);
    // A token written without a commit: `source.` and base64url of {"r":"1041","p":"src/claims.rs","l":[40,58]}.
    expect(decodePreview('source.eyJyIjoiMTA0MSIsInAiOiJzcmMvY2xhaW1zLnJzIiwibCI6WzQwLDU4XX0')).toEqual({
      kind: 'source',
      repositoryId: '1041',
      path: 'src/claims.rs',
      lines: [40, 58],
    });
    for (const invalid of ['1f3a9c', 'HEAD', '1F3A9C2', 7])
      expect(decodePreview(previewToken({ ...pinned, commit: invalid as string } as PreviewTarget))).toBeUndefined();
  });

  it('bounds the list filter and cursor like the conversation list request', () => {
    expect(threadsSearch({ q: '  retry  ', cursor: 'MjAyNi0xMC0yMQ' })).toEqual({
      source: undefined,
      q: 'retry',
      cursor: 'MjAyNi0xMC0yMQ',
    });
    expect(threadsSearch({ q: '123' })).toEqual({ source: undefined, q: '123', cursor: undefined });
    for (const q of ['', '   ', 'x'.repeat(201), 'a\u0000b', 'line\nbreak']) expect(threadsSearch({ q }).q).toBeUndefined();
    for (const cursor of ['', 'a/b', 'x'.repeat(201), 7]) expect(threadsSearch({ cursor }).cursor).toBeUndefined();
  });

  it('lists Web threads unless another source is chosen', () => {
    expect(
      ['slack', 'teams', 'api', 'all', 'web', 'Slack', 'Teams', 'github', 1].map((source) => threadsSearch({ source }).source),
    ).toEqual(['slack', 'teams', 'api', 'all', 'web', undefined, undefined, undefined, undefined]);
    expect(
      [undefined, 'web', 'slack', 'teams', 'api', 'all'].map((source) => sourceFilter(source as Parameters<typeof sourceFilter>[0])),
    ).toEqual(['Web', 'Web', 'Slack', 'Teams', 'Api', 'All']);
  });
});
