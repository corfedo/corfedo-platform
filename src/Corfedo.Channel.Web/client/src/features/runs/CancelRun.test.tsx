import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import { QueryClientProvider } from '@tanstack/react-query';
import type { BrowserSession, BrowserTenantOverview } from '../../api/generated';
import { browserClient } from '../../api/http';
import { ScopeContext } from '../../app/context';
import { SecurityScope } from '../../app/security';
import { tenantQuery } from '../access/queries';
import { CancelRun } from './CancelRun';
import { cancellationNote } from './model';
import { cancelRun } from './queries';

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

/** The action as a member with these workspace permissions sees it. */
function render(permissions: string[]) {
  const scope = new SecurityScope(session, tenant, vi.fn());
  scope.queries.setQueryData(tenantQuery(scope).queryKey, { permissions } as unknown as BrowserTenantOverview);
  return renderToStaticMarkup(
    <ScopeContext.Provider value={scope}>
      <QueryClientProvider client={scope.queries}>
        <CancelRun runId="run-1" label="Cancel the run of Ada Lovelace" compact />
      </QueryClientProvider>
    </ScopeContext.Provider>,
  );
}

describe('cancel run action', () => {
  beforeEach(() => {
    browserClient.setConfig({ baseUrl: 'http://corfedo.test' });
  });
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('is offered to holders of AI management only', () => {
    const offered = render(['AgentTracesRead', 'AiManage']);
    expect(offered).toContain('Cancel run</button>');
    expect(offered).toContain('aria-label="Cancel the run of Ada Lovelace"');
    expect(render(['AgentTracesRead'])).toBe('');
  });

  it('posts the administrator cancel with the antiforgery token', async () => {
    const calls: { method: string; path: string; csrf: string | null }[] = [];
    vi.stubGlobal('fetch', async (request: Request) => {
      calls.push({ method: request.method, path: new URL(request.url).pathname, csrf: request.headers.get('X-Corfedo-CSRF') });
      return new Response(JSON.stringify({ outcome: 'cancelled' }), { status: 200, headers: { 'Content-Type': 'application/json' } });
    });
    const result = await cancelRun(new SecurityScope(session, tenant, vi.fn()), 'run-1');
    expect(result).toEqual({ outcome: 'cancelled' });
    expect(calls).toEqual([{ method: 'POST', path: '/web-api/ai/traces/runs/run-1/cancel', csrf: 'csrf-test' }]);
  });
});

describe('cancellation note', () => {
  const now = new Date('2026-11-10T15:00:00');
  const at = new Date('2026-11-10T14:02:00').toISOString();

  it('names who cancelled the run and when', () => {
    expect(
      cancellationNote(
        {
          outcome: 'cancelled',
          cancellationRequestedAt: at,
          cancellationRequestedBy: 'actor-b',
          cancellationRequestedByName: 'Ada Lovelace',
        },
        now,
      ),
    ).toBe('Cancelled by Ada Lovelace at 2:02 PM');
    expect(
      cancellationNote(
        { outcome: null, cancellationRequestedAt: at, cancellationRequestedBy: 'actor-b', cancellationRequestedByName: null },
        now,
      ),
    ).toBe('Cancel requested by an unnamed account at 2:02 PM');
    expect(
      cancellationNote(
        { outcome: 'cancelled', cancellationRequestedAt: new Date('2026-11-09T14:02:00').toISOString(), cancellationRequestedBy: null },
        now,
      ),
    ).toBe('Cancelled at Nov 9, 2:02 PM');
    expect(cancellationNote({ outcome: 'completed', cancellationRequestedAt: null }, now)).toBeUndefined();
  });
});
