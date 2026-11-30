import { readFileSync } from 'node:fs';
import { describe, expect, it } from 'vitest';
import { createMemoryHistory, createRootRoute, createRoute, createRouter } from '@tanstack/react-router';
import { cursorSearch, groupSearch, memberSearch, searchSerialization } from './search';
import { previewToken, searchParams } from '../features/search/url';
import { codeSearch } from '../features/repositories/code/url';
import { directorySearch, processingSearch } from '../features/repositories/search';
import {
  advisoriesSearch,
  dependenciesSearch,
  detailSearch,
  findingsSearch,
  packageSearch,
  packagesSearch,
} from '../features/security/search';
import { findingToken } from '../features/security/model';
import { agentRunsSearch, runsSearch, traceSearch } from '../features/runs/url';
import { auditSearch } from '../features/audit/url';
import { fileToken, sourcesToken, threadSearch, threadsSearch } from '../features/conversations/url';
import { clientSearch } from '../features/connect/channels';

function router(url: string) {
  const root = createRootRoute();
  const search = createRoute({ getParentRoute: () => root, path: '/search', validateSearch: searchParams });
  const code = createRoute({ getParentRoute: () => root, path: '/code', validateSearch: codeSearch });
  const directory = createRoute({ getParentRoute: () => root, path: '/repositories', validateSearch: directorySearch });
  const processing = createRoute({ getParentRoute: () => root, path: '/processing', validateSearch: processingSearch });
  const members = createRoute({ getParentRoute: () => root, path: '/members', validateSearch: memberSearch });
  const groups = createRoute({ getParentRoute: () => root, path: '/groups', validateSearch: groupSearch });
  const pkg = createRoute({ getParentRoute: () => root, path: '/package', validateSearch: packageSearch });
  return createRouter({
    routeTree: root.addChildren([search, code, directory, processing, members, groups, pkg]),
    ...searchSerialization,
    history: createMemoryHistory({ initialEntries: [url] }),
  });
}

// The validated search of the route the URL matches.
function searchAt(url: string) {
  const r = router(url);
  return r.matchRoutes(r.state.location).at(-1)?.search;
}

const href = (to: string, search: Record<string, unknown>) => router('/').buildLocation({ to, search } as never).href;

describe('search parameter serialization', () => {
  it('keeps the quotes of a hand-written query', () => {
    expect(searchAt('/search?q=%22return%22')).toMatchObject({ q: '"return"' });
    expect(searchAt('/search?q="return" lang:go')).toMatchObject({ q: '"return" lang:go' });
    expect(searchAt('/search?q=[1]')).toMatchObject({ q: '[1]' });
    expect(searchAt('/search?q=123')).toMatchObject({ q: '123' });
    expect(searchAt('/search?q=null')).toMatchObject({ q: 'null' });
  });

  it('writes strings as they are', () => {
    expect(href('/search', { q: '"return"' })).toBe('/search?q=%22return%22');
    expect(href('/search', { q: '123' })).toBe('/search?q=123');
    expect(href('/code', { lines: '40-58', symbol: '3' })).toBe('/code?lines=40-58&symbol=3');
    expect(href('/code', { lines: '40' })).toBe('/code?lines=40');
  });

  it('reads text that looks like a number, a flag or null as text', () => {
    expect(searchAt('/members?q=123')).toMatchObject({ q: '123' });
    expect(searchAt('/groups?q=true')).toMatchObject({ q: 'true' });
    expect(searchAt('/repositories?q=2024')).toMatchObject({ q: '2024' });
    expect(searchAt('/package?version=1')).toMatchObject({ version: '1' });
    expect(searchAt('/processing?cursor=12345')).toMatchObject({ cursor: '12345' });
  });

  it('reads back the links it writes', () => {
    for (const [to, search] of [
      ['/members', { q: '123' }],
      ['/processing', { cursor: '12345' }],
      ['/search', { q: '"null" OR 1' }],
    ] as const)
      expect(searchAt(href(to, search))).toMatchObject(search);
  });

  it('reads numbers and flags that links write', () => {
    expect(searchAt('/code?lines=40&symbol=3')).toMatchObject({ lines: '40', symbol: '3' });
    expect(searchAt('/code?lines=58-40')).toMatchObject({ lines: '40-58' });
    expect(searchAt('/repositories?gone=true')).toMatchObject({ gone: 'true' });
    expect(searchAt('/search?q=Retry&page=abc')).toMatchObject({ q: 'Retry', page: 'abc' });
  });

  // The router validates a search again when it builds a location from an already validated one: on navigation, where the target is
  // typed search state, and after load, where it rebuilds the current location. Every validator must therefore accept its own output.
  // Keyed by the names router.tsx gives the validators; each case is a URL's search as parseSearch returns it, with only valid values.
  const id = '0b6c1a3e-2f4d-4c8a-9e1b-7d5f3a2c1e00';
  const validators: Record<string, [(search: Record<string, unknown>) => object, Record<string, string>[]]> = {
    codeBrowserSearch: [codeSearch, [{ commit: 'A'.repeat(40), lines: '58-40', symbol: '3' }, { symbol: '0' }]],
    searchParams: [
      searchParams,
      [
        {
          q: '"return" lang:go',
          page: 'abc',
          preview: previewToken({ kind: 'source', repositoryId: '42', path: 'src/a.rs', lines: [3, 9] }),
        },
      ],
    ],
    directorySearch: [
      directorySearch,
      [
        {
          q: '2024',
          source: id.toUpperCase(),
          status: 'searchable',
          build: 'failed',
          archived: 'only',
          fork: 'no',
          visibility: 'public',
          sort: 'indexed',
          gone: 'true',
          cursor: 'abc',
        },
      ],
    ],
    processingSearch: [processingSearch, [{ cursor: '12345' }]],
    memberSearch: [memberSearch, [{ q: '123', role: 'administrator', status: 'active', kind: 'people', group: id, cursor: 'abc' }]],
    groupSearch: [groupSearch, [{ q: 'true', cursor: 'abc' }]],
    cursorSearch: [cursorSearch, [{ cursor: 'abc' }]],
    findingsSearch: [
      findingsSearch,
      [
        {
          q: 'lodash',
          state: 'open,uncertain',
          severity: 'high',
          classification: 'malware',
          ecosystem: 'npm',
          package: 'npm/lodash',
          version: '4.17.20',
          upgrade: '4.17.21',
          advisory: 'GHSA-abcd-1234-wxyz',
          repository: '42',
          sort: 'newest',
          cursor: 'abc',
          preview: findingToken({ repositoryId: '42', findingId: '7' }),
        },
        { state: 'all' },
      ],
    ],
    advisoriesSearch: [
      advisoriesSearch,
      [{ q: 'lodash', severity: 'critical', affected: '1', cursor: '12', preview: 'advisory.GHSA-abcd-1234-wxyz' }],
    ],
    dependenciesSearch: [
      dependenciesSearch,
      [{ view: 'packages', all: '1', q: 'react', ecosystem: 'github-actions', vulnerable: '1', cursor: 'abc' }],
    ],
    packagesSearch: [packagesSearch, [{ q: 'react', ecosystem: 'cargo', findings: '1', cursor: 'abc' }]],
    packageSearch: [packageSearch, [{ version: '1', cursor: 'abc', preview: 'advisory.GHSA-abcd-1234-wxyz' }]],
    detailSearch: [detailSearch, [{ preview: 'advisory.GHSA-abcd-1234-wxyz' }]],
    threadsSearch: [threadsSearch, [{ source: 'slack', q: '2024', cursor: 'abc' }]],
    threadSearch: [threadSearch, [{ preview: sourcesToken(id), tab: 'files' }, { preview: fileToken({ path: 'notes.md', version: 2 }) }]],
    runsSearch: [
      runsSearch,
      [{ origin: 'mcp', outcome: 'failed', profile: id, from: '2026-11-01', to: '2026-11-17', q: '42', cursor: 'abc' }],
    ],
    agentRunsSearch: [agentRunsSearch, [{ actor: id, origin: 'api', outcome: 'completed', from: '2026-11-01', cursor: 'abc' }]],
    traceSearch: [traceSearch, [{ node: 'run' }, { node: `attempt:${'a'.repeat(32)}:2` }]],
    auditSearch: [auditSearch, [{ actor: id, category: 'access,sign_in', from: '2026-11-01', to: '2026-11-17', cursor: 'abc' }]],
    clientSearch: [clientSearch, [{ client: 'cursor' }]],
  };

  it('has cases for every route validator of the app router', () => {
    const source = readFileSync(new URL('../app/router.tsx', import.meta.url), 'utf8');
    const used = new Set([...source.matchAll(/validateSearch: (\w+)/g)].map((match) => match[1]));
    expect([...used].sort()).toEqual(Object.keys(validators).sort());
  });

  it.each(Object.entries(validators))('%s keeps a validated search when it is validated again', (_, [validate, cases]) => {
    for (const raw of cases) {
      const once = validate(raw) as Record<string, unknown>;
      expect(Object.keys(raw).filter((key) => once[key] === undefined)).toEqual([]);
      expect(validate(once)).toEqual(once);
    }
  });

  it('keeps the code browser symbol after the router loads its link', async () => {
    const r = router('/code?lines=40&symbol=3');
    await r.load();
    expect(r.state.location.href).toBe('/code?lines=40&symbol=3');
    expect(r.state.matches.at(-1)?.search).toMatchObject({ lines: '40', symbol: '3' });
  });
});
