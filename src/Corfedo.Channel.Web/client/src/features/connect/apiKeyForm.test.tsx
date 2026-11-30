import { afterEach, describe, expect, it, vi } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import { QueryClientProvider } from '@tanstack/react-query';
import type { BrowserSession } from '../../api/generated';
import { ScopeContext } from '../../app/context';
import { SecurityScope } from '../../app/security';
import { browserClient } from '../../api/http';
import { ApiKeyForm, keyCapabilities, permissionLabels } from './ApiKeyForm';
import { keyRepositoryCheckQuery } from './queries';

const none = { code: false, dependencies: false, security: false, ai: false };

describe('API key permissions', () => {
  it('grants the chosen repository permissions and AI only with code read', () => {
    expect(keyCapabilities({ ...none, code: true, dependencies: true })).toEqual([
      'corfedo:repositories:code:read',
      'corfedo:repositories:dependencies:read',
    ]);
    expect(keyCapabilities({ ...none, security: true })).toEqual(['corfedo:repositories:security:read']);
    expect(keyCapabilities({ ...none, code: true, ai: true })).toEqual(['corfedo:repositories:code:read', 'corfedo:ai:invoke']);
    expect(keyCapabilities({ ...none, dependencies: true, ai: true })).toEqual(['corfedo:repositories:dependencies:read']);
    expect(keyCapabilities(none)).toEqual([]);
  });

  it('names repository permissions first and unknown scopes as they are', () => {
    expect(
      permissionLabels([
        'corfedo:ai:invoke',
        'corfedo:repositories:security:read',
        'corfedo:repositories:dependencies:read',
        'corfedo:repositories:code:read',
      ]),
    ).toEqual(['Search and read code', 'Dependencies', 'Security findings', 'Ask Corfedo AI']);
    expect(permissionLabels(['corfedo:other', 'corfedo:ai:invoke'])).toEqual(['Ask Corfedo AI', 'corfedo:other']);
    expect(permissionLabels(['corfedo:tenant:workspace-contexts:write', 'corfedo:tenant:contexts:read'])).toEqual([
      'Read saved contexts',
      'Manage workspace contexts',
    ]);
  });

  it('summarises the default access as code and dependency read on all repositories', () => {
    const session = {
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
    } satisfies BrowserSession;
    const scope = new SecurityScope(session, { tenantId: 'tenant-a', name: 'A', origin: 'https://alpha.corfedo.test/' }, () => undefined);
    const html = renderToStaticMarkup(
      <ScopeContext.Provider value={scope}>
        <QueryClientProvider client={scope.queries}>
          <ApiKeyForm
            policy={{ enabled: true, defaultLifetimeDays: 30 }}
            aiAvailable
            submitting={false}
            onSubmit={() => undefined}
            onCancel={() => undefined}
          />
        </QueryClientProvider>
      </ScopeContext.Provider>,
    );
    expect(html).toContain('Search and read code, Dependencies · all repositories');
  });
});

describe('API key repository check', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('sends the session antiforgery token and returns the unavailable repositories', async () => {
    const session = {
      actorId: 'actor-a',
      securityContext: 'session-a:1:1',
      tenantId: 'tenant-a',
      antiforgeryToken: 'csrf-test',
    } as BrowserSession;
    const requests: Request[] = [];
    vi.stubGlobal('fetch', async (request: Request) => {
      requests.push(request);
      return new Response(JSON.stringify({ unavailableRepositoryIds: ['8'] }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    });
    browserClient.setConfig({ baseUrl: 'http://corfedo.test' });
    const query = keyRepositoryCheckQuery(new SecurityScope(session, undefined, vi.fn()), ['corfedo:repositories:code:read'], ['5', '8']);
    const unavailable = await query.queryFn!({ signal: new AbortController().signal } as never);
    expect([...unavailable]).toEqual(['8']);
    expect(requests[0].headers.get('X-Corfedo-CSRF')).toBe('csrf-test');
    expect(await requests[0].json()).toEqual({ capabilities: ['corfedo:repositories:code:read'], repositoryIds: ['5', '8'] });
  });
});
