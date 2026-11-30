import { describe, expect, it } from 'vitest';
import { argumentSummary, codeSearch, parseArguments } from './toolArguments';

describe('tool arguments', () => {
  it('recovers the string fields of arguments cut short', () => {
    expect(parseArguments('{"repository":"corfedo-platform","path":"src/Very/Long…')).toEqual({
      repository: 'corfedo-platform',
      path: 'src/Very/Long…',
    });
    expect(parseArguments('not json')).toEqual({});
  });

  it('shortens the main arguments of known tools', () => {
    expect(argumentSummary('list_tree', { repository: 'corfedo/corfedo-search', directory: 'src' })).toBe('corfedo-search/src');
    expect(argumentSummary('search_code', { query: 'dpop nonce', repositories: ['github.com/corfedo/corfedo-platform'] })).toBe(
      'dpop nonce in corfedo-platform',
    );
    expect(argumentSummary('list_repositories', { query: 'etcd' })).toBe('“etcd”');
    expect(argumentSummary('list_repositories', {})).toBeUndefined();
    expect(argumentSummary('run_script', { code: '\n  // Count the callers per repository.\nconst hits = [];' })).toBe(
      '// Count the callers per repository.',
    );
    expect(argumentSummary('run_script', { code: `const x = ${'1'.repeat(80)};` })).toHaveLength(60);
  });

  it('keeps a code search query as written, with its own phrase quotes and no added ones', () => {
    expect(codeSearch({ query: '"Shutdown(" OR "RegisterOnShutdown"', repositories: ['github.com/gin-gonic/gin'] })).toEqual({
      query: '"Shutdown(" OR "RegisterOnShutdown"',
      within: 'in gin',
    });
    expect(codeSearch({ query: 'DefaultBodyLimit' })).toEqual({ query: 'DefaultBodyLimit', within: undefined });
    expect(codeSearch({ repositories: ['gin'] })).toBeUndefined();
  });
});
