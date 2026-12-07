import { describe, expect, it } from 'vitest';
import type { BrowserRepositoryDirectoryEntry } from '../../api/generated';
import {
  buildOfToken,
  buildStates,
  canonicalName,
  inProgress,
  providerMark,
  rasterType,
  reach,
  repositoryPath,
  resolveRepositoryPath,
  shortCommit,
  statusDescription,
  statusNote,
  statusOfToken,
  statuses,
  tokenOfBuild,
  tokenOfStatus,
} from './model';
import { documentHeadings } from '../../components/corfedo/Markdown';
import { directorySearch } from './search';

const entry = (extra: Partial<BrowserRepositoryDirectoryEntry> = {}): BrowserRepositoryDirectoryEntry => ({
  repositoryId: '1',
  name: 'github.com/corfedo/corfedo-search',
  provider: 'GitHub',
  forgeHost: 'github.com',
  codeReadable: true,
  status: 'Searchable',
  failedAtLatestCommit: false,
  archived: false,
  fork: false,
  public: false,
  indexingEnabled: true,
  ...extra,
});

describe('directory search', () => {
  it('keeps valid filters and drops malformed ones to their defaults', () => {
    expect(
      directorySearch({
        q: 'corfedo',
        source: 'A1B2C3D4-0000-4000-8000-000000000001',
        status: 'not-indexed',
        build: 'in-progress',
        sort: 'indexed',
        cursor: 'abc_-1',
      }),
    ).toEqual({
      q: 'corfedo',
      source: 'a1b2c3d4-0000-4000-8000-000000000001',
      status: 'not-indexed',
      build: 'in-progress',
      sort: 'indexed',
      cursor: 'abc_-1',
    });
    expect(
      directorySearch({ q: '  ', source: 'github', status: 'NotIndexed', build: 'InProgress', sort: 'published', cursor: 'a b' }),
    ).toEqual({ q: undefined, source: undefined, status: undefined, build: undefined, sort: undefined, cursor: undefined });
    // The forge-flag filters take the code search qualifiers' values.
    expect(directorySearch({ archived: 'only', fork: 'no', visibility: 'private' })).toMatchObject({
      archived: 'only',
      fork: 'no',
      visibility: 'private',
    });
    expect(directorySearch({ archived: 'yes', fork: 'true', visibility: 'internal' })).toMatchObject({
      archived: undefined,
      fork: undefined,
      visibility: undefined,
    });
    // Name is the default order and stays out of the URL.
    expect(directorySearch({ sort: 'name' }).sort).toBeUndefined();
    expect(directorySearch({ q: 'x'.repeat(257) }).q).toBeUndefined();
    // Only the gone listing is a flag; anything else lists repositories present on their forge.
    expect(['true', 'yes', 'false'].map((gone) => directorySearch({ gone }).gone)).toEqual(['true', undefined, undefined]);
  });
  it('maps every status and build state to a URL token and back', () => {
    for (const status of statuses) expect(statusOfToken(tokenOfStatus(status))).toBe(status);
    for (const state of buildStates) expect(buildOfToken(tokenOfBuild(state))).toBe(state);
  });
});

describe('directory rows', () => {
  it('shows the path without the forge host, and the canonical name when the host carries a port or path prefix', () => {
    expect(repositoryPath(entry())).toBe('corfedo/corfedo-search');
    expect(repositoryPath(entry({ name: 'git.example.com/team/sub/app', forgeHost: 'git.example.com' }))).toBe('team/sub/app');
    expect(repositoryPath(entry({ name: 'git.example.com:8443/team/app', forgeHost: 'git.example.com' }))).toBe(
      'git.example.com:8443/team/app',
    );
    expect(repositoryPath(entry({ name: 'other/app', forgeHost: 'github.com' }))).toBe('other/app');
  });
  it('refreshes only while a build is preparing and marks forges without a logo generically', () => {
    expect([
      inProgress(entry({ build: { state: 'InProgress', phase: 'Queued' } })),
      inProgress(entry({ build: { state: 'Failed' } })),
      inProgress(entry()),
    ]).toEqual([true, false, false]);
    expect([providerMark('AzureDevOps'), providerMark('Gerrit'), providerMark('GenericGit')]).toEqual([
      'azure-devops',
      'gerrit',
      undefined,
    ]);
    expect(shortCommit('1f3a9c2e5b7d')).toBe('1f3a9c2');
  });
  it('counts Searchable alone as searchable in the summary', () => {
    expect(
      reach({
        total: '17',
        gone: 0,
        indexingOff: 0,
        statuses: [
          { status: 'Searchable', repositories: 2 },
          { status: 'Unavailable', repositories: '1' },
          { status: 'NotIndexed', repositories: 14 },
        ],
        builds: [{ state: 'InProgress', repositories: 1 }],
      }),
    ).toEqual({ total: 17, searchable: 2, notIndexed: 14 });
    expect(reach({ total: 0, gone: 0, indexingOff: 0, statuses: [], builds: [] })).toEqual({ total: 0, searchable: 0, notIndexed: 0 });
  });
  it('notes the next index of a searchable repository and why another is not searchable', () => {
    expect([
      statusNote({ status: 'Searchable' }),
      statusNote({ status: 'Searchable', build: { state: 'InProgress', phase: 'Uploading' } }),
      statusNote({ status: 'Searchable', build: { state: 'Failed' } }),
      statusNote({ status: 'Indexing', build: { state: 'InProgress', phase: 'Indexing' } }),
      statusNote({ status: 'Failed', build: { state: 'Failed' } }),
      statusNote({ status: 'Unavailable' }),
    ]).toEqual([undefined, 'Updating: uploading', 'Update failed', 'Indexing: building index', 'Indexing failed', 'Unavailable']);
    expect(statusDescription({ status: 'Searchable', build: { state: 'Failed' } })).toBe(
      'Search uses the indexed commit. Indexing a newer commit failed.',
    );
    expect(statusDescription({ status: 'Failed', build: { state: 'Failed' } })).toBe('Indexing failed before the first index was ready.');
    // Indexing off is beside the status: a repository with an index stays searchable at its indexed commit.
    expect(statusNote({ status: 'Searchable', indexingEnabled: false })).toBe('Indexing off');
    expect(statusNote({ status: 'NotIndexed', indexingEnabled: false })).toBe('Indexing off');
    expect(statusDescription({ status: 'Searchable', indexingEnabled: false })).toBe(
      'Search uses the indexed commit. Indexing is turned off, so newer commits are not indexed.',
    );
    expect(statusDescription({ status: 'NotIndexed', indexingEnabled: false })).toBe('Indexing is turned off for this repository.');
  });
});

describe('repository overview', () => {
  it('builds the canonical name from the forge origin and current name', () => {
    expect(canonicalName('https://github.com/', 'corfedo/corfedo-search')).toBe('github.com/corfedo/corfedo-search');
    expect(canonicalName('https://git.example.com:8443/scm', 'team/app')).toBe('git.example.com:8443/scm/team/app');
  });
  it('resolves document links against the document directory and keeps them inside the repository', () => {
    expect(resolveRepositoryPath('README.md', 'docs/setup.md#install')).toBe('docs/setup.md');
    expect(resolveRepositoryPath('docs/guide/intro.md', '../api%20notes.md?plain=1')).toBe('docs/api notes.md');
    expect(resolveRepositoryPath('docs/intro.md', '/src/./lib.rs')).toBe('src/lib.rs');
    expect(resolveRepositoryPath('README.md', '../outside.md')).toBeUndefined();
    expect(resolveRepositoryPath('README.md', '#top')).toBeUndefined();
    expect(rasterType('assets/Logo.PNG')).toBe('image/png');
    expect(rasterType('assets/logo.svg')).toBeUndefined();
  });
  it('lists second-level headings outside code fences with unique anchors', () => {
    const text = '# Title\n## Install\n```sh\n## not a heading\n```\n## Use the `cli`\n## Install\n### Deeper';
    expect(documentHeadings(text)).toEqual([
      { text: 'Install', anchor: 'user-content-install' },
      { text: 'Use the cli', anchor: 'user-content-use-the-cli' },
      { text: 'Install', anchor: 'user-content-install-1' },
    ]);
  });
});
