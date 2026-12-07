import { afterEach, expect, it, vi } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import type { BrowserSession } from '../../api/generated';
import { browserClient } from '../../api/http';
import { ScopeContext } from '../../app/context';
import { SecurityScope } from '../../app/security';
import { MultiSelect, useRepositoryCandidateSource, type Choice, type ChoiceSource } from './Selection';

const source: ChoiceSource = {
  key: ['test'],
  placeholder: 'Search repositories',
  empty: () => 'No repository matches.',
  load: async () => ({ choices: [] }),
};
const choice = (id: string): Choice => ({ id, name: `Entry ${id}` });

it('shows the chosen entries and a collapsed Add button until the search is opened', () => {
  const html = renderToStaticMarkup(
    <MultiSelect label="Repositories" source={source} value={[choice('a'), choice('b')]} onChange={() => {}} />,
  );
  const add = html.match(/<button[^>]*>(?:<svg.*?<\/svg>)?Add repositories<\/button>/)?.[0];
  expect(add).toContain('aria-expanded="false"');
  const panel = add?.match(/aria-controls="([^"]+)"/)?.[1];
  expect(panel).toBeTruthy();
  expect(html).not.toContain(`id="${panel}"`);
  expect(html).not.toContain('role="listbox"');
  expect(html).not.toContain('Done');
  expect([...html.matchAll(/aria-label="Remove ([^"]+)"/g)].map((match) => match[1])).toEqual(['Entry a', 'Entry b']);
  expect(html).toContain('Clear all');
});

afterEach(() => {
  vi.unstubAllGlobals();
});

it('searches the members and groups a repository administrator can add to that repository', async () => {
  browserClient.setConfig({ baseUrl: 'http://corfedo.test' });
  const session = {
    actorId: 'actor-a',
    securityContext: 'session-a:1:1',
    antiforgeryToken: 'csrf',
    tenantId: 'tenant-a',
  } as BrowserSession;
  const scope = new SecurityScope(session, { tenantId: 'tenant-a', name: 'A', origin: 'https://alpha.corfedo.test/' }, vi.fn());
  let source: ChoiceSource | undefined;
  function Capture() {
    source = useRepositoryCandidateSource('repo-1');
    return null;
  }
  renderToStaticMarkup(
    <ScopeContext.Provider value={scope}>
      <Capture />
    </ScopeContext.Provider>,
  );
  const requests: URL[] = [];
  vi.stubGlobal('fetch', async (request: Request) => {
    requests.push(new URL(request.url));
    const entries = [
      { kind: 'User', id: 'u1', name: 'Ada Lovelace' },
      { kind: 'Group', id: 'g1', name: 'Engineering' },
    ];
    return new Response(JSON.stringify({ entries, nextCursor: 'next' }), { status: 200, headers: { 'Content-Type': 'application/json' } });
  });
  const page = await source!.load('ada', undefined, new AbortController().signal);
  expect(requests.map((url) => `${url.pathname}?${url.searchParams}`)).toEqual([
    '/web-api/repositories/repo-1/access/candidates?q=ada&limit=50',
  ]);
  expect(page).toEqual({
    choices: [
      { id: 'u1', name: 'Ada Lovelace', detail: 'Member', kind: 'User' },
      { id: 'g1', name: 'Engineering', detail: 'Group', kind: 'Group' },
    ],
    nextCursor: 'next',
  });
});
