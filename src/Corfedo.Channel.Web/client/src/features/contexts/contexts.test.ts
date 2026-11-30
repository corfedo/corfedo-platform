import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { BrowserCodeSearchPage, BrowserSession } from '../../api/generated';
import { browserClient } from '../../api/http';
import { SecurityScope } from '../../app/security';
import { canSaveScope, contextFilter, repositoryChanges, scopeListing } from './model';
import { includedRepositories } from './SaveContextDialog';

describe('context model', () => {
  it('quotes a context filter only when the name has spaces', () => {
    expect(contextFilter('backend')).toBe('context:backend');
    expect(contextFilter('Backend services')).toBe('context:"Backend services"');
    expect(contextFilter('say "hi"')).toBe('context:"say \\"hi\\""');
  });

  it('lists the repositories of a query from its scope filters alone', () => {
    expect(scopeListing('retry org:acme -repo:^github\\.com/acme/legacy$ lang:go context:"Backend services"')).toBe(
      'org:acme -repo:^github\\.com/acme/legacy$ context:"Backend services" type:repo',
    );
    expect(scopeListing('(repo:a or repo:b) foo')).toBe('(repo:a or repo:b) type:repo');
    expect(scopeListing('NOT repo:a foo')).toBe('NOT repo:a type:repo');
    expect(scopeListing('repo:a or org:b')).toBe('(repo:a or org:b) type:repo');
    expect(scopeListing('content:/x repo:^y$ z/')).toBe('type:repo');
  });

  it('offers Save as context for a query with a scope filter whose scope includes 1 to 1,000 repositories', () => {
    expect(canSaveScope('retry org:acme', 3)).toBe(true);
    expect(canSaveScope('org:acme', 1000)).toBe(true);
    expect(canSaveScope('org:acme', 1001)).toBe(false);
    expect(canSaveScope('org:acme', 0)).toBe(false);
    expect(canSaveScope('retry lang:go', 3)).toBe(false);
  });

  it('turns the saved repositories into the draft with additions and removals', () => {
    expect(repositoryChanges(['1', '2', '3'], ['2', '3', '4'])).toEqual({ add: ['4'], remove: ['1'] });
  });
});

describe('save as context', () => {
  const session: BrowserSession = {
    actorId: 'actor-a',
    sessionId: 'session-a',
    connectionId: 'connection-a',
    securityContext: 'session-a:1:1',
    expiresAt: '2030-01-01T00:00:00Z',
    singleTenant: false,
    tenantId: 'tenant-a',
    workspaces: [],
    standing: 'Active',
    antiforgeryToken: 'csrf-test',
  };
  const tenant = { tenantId: 'tenant-a', name: 'A', origin: 'https://alpha.corfedo.test/' };
  const listing = (ids: string[], continuation?: string): BrowserCodeSearchPage => ({
    status: 'Complete',
    resultType: 'Repository',
    repositories: [],
    repositoryTable: [],
    coverage: { total: 0, complete: 0, partial: 0, unavailable: 0 },
    scopeReduced: false,
    outputTruncated: false,
    unsearchedTexts: [],
    continuation,
    results: ids.map((id) => ({ kind: 'Repository', repositoryId: id, repository: `github.com/acme/${id}` })),
  });
  const bodies: unknown[] = [];
  const serve = (...pages: BrowserCodeSearchPage[]) =>
    vi.stubGlobal('fetch', async (request: Request) => {
      bodies.push(JSON.parse(await request.text()));
      return new Response(JSON.stringify(pages.shift()), { status: 200, headers: { 'Content-Type': 'application/json' } });
    });
  const run = (query: string) => includedRepositories(new SecurityScope(session, tenant, vi.fn()), query, new AbortController().signal);
  beforeEach(() => {
    browserClient.setConfig({ baseUrl: 'http://corfedo.test' });
    bodies.length = 0;
  });
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('collects the included repositories page by page without recording history', async () => {
    serve(listing(['1', '2'], 'next'), listing(['3']));
    expect(await run('retry org:acme')).toEqual(['1', '2', '3']);
    expect(bodies).toMatchObject([
      { query: 'org:acme type:repo', recordHistory: false },
      { query: 'org:acme type:repo', continuation: 'next' },
    ]);
  });

  it('stops when the scope holds more repositories than a context', async () => {
    serve(
      listing(
        Array.from({ length: 1001 }, (_, index) => `${index}`),
        'next',
      ),
    );
    await expect(run('org:acme')).rejects.toThrow('A context holds at most 1,000 repositories.');
    expect(bodies).toHaveLength(1);
  });
});
