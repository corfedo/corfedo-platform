import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import { QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRootRoute, createRoute, createRouter, RouterProvider } from '@tanstack/react-router';
import {
  browserCreateGroup,
  browserGroupMembers,
  browserGroups,
  browserMembers,
  browserRepositoryCandidates,
  browserScimProvisioning,
  type BrowserSession,
} from '../../api/generated';
import { BrowserError, browserClient, responseData } from '../../api/http';
import { ScopeContext } from '../../app/context';
import { BrowserSecurity } from '../../app/security';
import { writeAction } from '../../app/writeAction';
import { tenantQuery } from '../../features/access/queries';
import { GroupsPage } from '../../features/groups/GroupsPage';
import { groupsQuery } from '../../features/groups/queries';
import { TooltipProvider } from '@/components/ui/tooltip';
import { demoParts } from '../parts';
import { exampleConversationPrefix, exampleRunPrefix } from '../showcase/example';
import { okta } from '../showcase/signin';
import { ExampleFrame, repositorySearch } from './frame';
import { demoSecurity, demoWrites, exampleScope } from './scope';

const session = { actorId: 'visitor', securityContext: 'session:1', antiforgeryToken: 'csrf', tenantId: 'demo' } as BrowserSession;
const reason = 'Not available in the public demo.';

describe('example workspace scope', () => {
  const live = vi.fn<typeof fetch>();
  beforeEach(() => {
    browserClient.setConfig({ baseUrl: 'http://corfedo.test' });
    live.mockReset();
    vi.stubGlobal('fetch', live);
  });
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('renders the Groups page from the example workspace without a request to the Web API', async () => {
    const scope = exampleScope(session, vi.fn());
    await Promise.all([scope.queries.fetchQuery(tenantQuery(scope)), scope.queries.fetchQuery(groupsQuery(scope, {}))]);
    const root = createRootRoute();
    const page = createRoute({
      getParentRoute: () => root,
      path: '/settings/groups',
      component: () => (
        <ExampleFrame>
          <GroupsPage search={{}} />
        </ExampleFrame>
      ),
    });
    const router = createRouter({
      routeTree: root.addChildren([page]),
      history: createMemoryHistory({ initialEntries: ['/settings/groups'] }),
    });
    await router.load();
    const html = renderToStaticMarkup(
      <ScopeContext.Provider value={scope}>
        <QueryClientProvider client={scope.queries}>
          <TooltipProvider>
            <RouterProvider router={router} />
          </TooltipProvider>
        </QueryClientProvider>
      </ScopeContext.Provider>,
    );
    expect(html).toContain('Workspace administrators');
    expect(html).toContain('Example data');
    // The example scope refuses writes with a reason, so the page still offers creating a group; its dialog's final action is disabled.
    expect(html).toContain('Create group');
    expect(live).not.toHaveBeenCalled();
  });

  it('refuses writes in the hook and in the transport', async () => {
    const scope = exampleScope(session, vi.fn());
    expect(writeAction(scope.writes, ['GroupsWrite'], 'GroupsWrite')).toEqual({ disabled: true, reason });
    const write = responseData(browserCreateGroup({ client: scope.client, headers: scope.headers, body: { name: 'Platform' } }));
    await expect(write).rejects.toMatchObject({ status: 403, message: reason });
    await expect(write).rejects.toBeInstanceOf(BrowserError);
    expect(live).not.toHaveBeenCalled();
  });

  it('pages and filters the fixtures by the query string', async () => {
    const scope = exampleScope(session, vi.fn());
    const first = await responseData(browserGroups({ client: scope.client, query: { limit: 30 } }));
    expect(first.groups).toHaveLength(30);
    const rest = await responseData(browserGroups({ client: scope.client, query: { limit: 30, cursor: first.nextCursor! } }));
    expect(rest.groups).toHaveLength(10);
    expect(rest.nextCursor).toBeUndefined();
    const found = await responseData(browserGroups({ client: scope.client, query: { q: 'security' } }));
    expect(found.groups.map((group) => group.name)).toEqual(expect.arrayContaining(['Security', 'Application security']));
    const candidates = await responseData(
      browserRepositoryCandidates({ client: scope.client, path: { repositoryId: '14' }, query: { limit: 500 } }),
    );
    expect(new Set(candidates.entries.map((entry) => entry.kind))).toEqual(new Set(['User', 'Group']));
  });

  it('passes the listed live reads to the Web API and answers unknown reads with 404', async () => {
    const scope = exampleScope(session, vi.fn());
    live.mockResolvedValue(new Response(JSON.stringify({ total: 1 }), { status: 200, headers: { 'Content-Type': 'application/json' } }));
    await expect(responseData(scope.client.get({ url: '/web-api/repositories/summary' }))).resolves.toEqual({ total: 1 });
    expect((live.mock.calls[0]![0] as Request).url).toBe('http://corfedo.test/web-api/repositories/summary');
    await expect(responseData(scope.client.get({ url: '/web-api/search/history' }))).rejects.toMatchObject({ status: 404 });
    expect(live).toHaveBeenCalledTimes(1);
  });

  it('shows Okta provisioning, every member status, and group members with the status of the example members', async () => {
    const scope = exampleScope(session, vi.fn());
    const { directory } = await responseData(browserScimProvisioning({ client: scope.client, path: { connectionId: okta } }));
    expect(directory?.state).toBe('Required');
    const { members } = await responseData(browserMembers({ client: scope.client, query: { limit: 100 } }));
    expect(new Set(members.flatMap((member) => member.status))).toEqual(
      new Set(['Active', 'Suspended', 'DirectoryDeactivated', 'NotProvisioned', 'AccountDisabled']),
    );
    const status = new Map(members.map((member) => [member.actorId, member.status]));
    const { groups } = await responseData(browserGroups({ client: scope.client, query: { limit: 100 } }));
    expect(groups.filter((group) => group.source === 'Directory').map((group) => group.sourceDirectory?.connectionName)).toEqual([
      'Okta',
      'Okta',
    ]);
    for (const group of groups) {
      const page = await responseData(
        browserGroupMembers({ client: scope.client, path: { groupId: group.groupId }, query: { limit: 100 } }),
      );
      for (const member of page.members) expect(member.status).toEqual(status.get(member.actorId));
    }
    expect(live).not.toHaveBeenCalled();
  });

  it('pairs the visitor’s workspace, which refuses the hook’s writes, with the example scope', () => {
    const security = new BrowserSecurity(session, vi.fn(), demoSecurity);
    const scope = security.select({ tenantId: 'demo', name: 'Demo', origin: 'http://corfedo.test' });
    expect(scope.writes).toEqual(demoWrites);
    expect(scope.client).toBe(browserClient);
    expect(security.example?.tenant?.name).toBe('Acme');
    const example = security.example!;
    security.dispose();
    expect(example.signal.aborted).toBe(true);
  });

  it('shows Settings and the example conversations in the example scope, and other threads in the visitor’s workspace', () => {
    const security = new BrowserSecurity(session, vi.fn(), demoSecurity);
    security.select({ tenantId: 'demo', name: 'Demo', origin: 'http://corfedo.test' });
    const { settings, thread, run } = demoParts.router!;
    expect(settings!(security)?.scope).toBe(security.example);
    expect(thread!(security, `${exampleConversationPrefix}0000-4000-8000-000000000001`)?.scope).toBe(security.example);
    expect(thread!(security, '6f1c2a4e-0000-4000-8000-000000000001')).toBeUndefined();
    expect(run!(security, `${exampleRunPrefix}0000-4000-8000-000000000001`)?.scope).toBe(security.example);
    expect(run!(security, '6f1c2a4e-0000-4000-8000-000000000001')).toBeUndefined();
  });

  it('searches an example context by its repositories’ names', () => {
    const entry = {
      context: { name: 'Mobile apps' },
      repositories: [
        { forgeHost: 'github.com', name: 'square/okhttp' },
        { forgeHost: 'github.com', name: 'a.b/c' },
      ],
    };
    expect(repositorySearch(entry as Parameters<typeof repositorySearch>[0])).toBe(
      'repo:^(github\\.com\\/square\\/okhttp|github\\.com\\/a\\.b\\/c)$',
    );
  });
});
