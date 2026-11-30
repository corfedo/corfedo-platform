import { describe, expect, it } from 'vitest';
import type { BrowserCodeTree } from '../../../api/generated';
import { treeRows, type DirectoryState } from './Tree';

const page = (...paths: string[]): BrowserCodeTree => ({
  status: 'Found',
  repository: 'acme/app',
  revision: 'abc',
  partialReasons: [],
  entries: paths.map((path) => ({ path: path.replace(/\/$/, ''), directory: path.endsWith('/'), sizeBytes: path.endsWith('/') ? 0 : 1 })),
});
const state = (pages: BrowserCodeTree[], more = false): DirectoryState => ({ pages, failed: false, more, failedMore: false });
const shown = (rows: ReturnType<typeof treeRows>) =>
  rows.map((row) => (row.kind === 'entry' ? `${'  '.repeat(row.depth)}${row.entry.path}` : `${'  '.repeat(row.depth)}<${row.kind}>`));

describe('code tree rows', () => {
  it('keeps the server order and adds a later page after the rows already shown', () => {
    const first = new Map([['', state([page('src/', 'docs/', 'a.md')], true)]]);
    expect(shown(treeRows(first, new Set()))).toEqual(['src', 'docs', 'a.md', '<more>']);
    const second = new Map([['', state([page('src/', 'docs/', 'a.md'), page('b.md')])]]);
    expect(shown(treeRows(second, new Set()))).toEqual(['src', 'docs', 'a.md', 'b.md']);
  });

  it('nests expanded directories, marks loading and failed ones, and says when the root is empty', () => {
    const directories = new Map<string, DirectoryState>([
      ['', state([page('src/', 'lib/', 'z.md')])],
      ['src', state([page('src/core/', 'src/a.ts')], true)],
      ['src/core', { failed: true, more: false, failedMore: false }],
    ]);
    expect(shown(treeRows(directories, new Set(['src', 'src/core', 'lib'])))).toEqual([
      'src',
      '  src/core',
      '    <failed>',
      '  src/a.ts',
      '  <more>',
      'lib',
      '  <loading>',
      'z.md',
    ]);
    expect(shown(treeRows(new Map([['', state([page()])]]), new Set()))).toEqual(['<empty>']);
    expect(shown(treeRows(new Map([['', { ...state([page('a.md')], true), failedMore: true }]]), new Set()))).toEqual([
      'a.md',
      '<failedMore>',
    ]);
  });
});
