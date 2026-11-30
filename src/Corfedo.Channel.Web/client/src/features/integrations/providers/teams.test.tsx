import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import { QueryClientProvider } from '@tanstack/react-query';
import type { BrowserIntegration, BrowserSession, BrowserTenantOverview } from '../../../api/generated';
import { browserClient } from '../../../api/http';
import { ScopeContext } from '../../../app/context';
import { SecurityScope } from '../../../app/security';
import { SettingRows } from '../../../components/corfedo/SettingRows';
import { TooltipProvider } from '@/components/ui/tooltip';
import { tenantQuery } from '../../access/queries';
import { teamsInstallationQuery } from '../queries';
import { changeTeamsIntegration, personalChatThreads, teams } from './teams';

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
const entry = { summary: { installationId: 'installation-1', revision: '7', provider: 'Teams' } } as unknown as BrowserIntegration;

function Answers({ writable }: { writable: boolean }) {
  return <SettingRows>{teams.useInstallation!(entry, writable).answers}</SettingRows>;
}

/** The Answers rows of a Teams integration whose setting is `on`, or not loaded yet without it. */
function render(on: boolean | undefined, writable = true) {
  const scope = new SecurityScope(session, tenant, vi.fn());
  scope.queries.setQueryData(tenantQuery(scope).queryKey, {
    permissions: ['IntegrationsRead', 'IntegrationsWrite'],
  } as unknown as BrowserTenantOverview);
  if (on !== undefined) scope.queries.setQueryData(teamsInstallationQuery(scope, 'installation-1').queryKey, { personalChatThreads: on });
  return renderToStaticMarkup(
    <ScopeContext.Provider value={scope}>
      <QueryClientProvider client={scope.queries}>
        <TooltipProvider>
          <Answers writable={writable} />
        </TooltipProvider>
      </QueryClientProvider>
    </ScopeContext.Provider>,
  );
}

describe('answer in threads in personal chats', () => {
  beforeEach(() => {
    browserClient.setConfig({ baseUrl: 'http://corfedo.test' });
  });
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('shows the saved setting as a switch with its purpose', () => {
    const on = render(true),
      off = render(false);
    expect(on).toContain(personalChatThreads.name);
    expect(on).toContain(personalChatThreads.value);
    expect(on).toMatch(/role="switch"[^>]*aria-checked="true"/);
    expect(on).toContain(`aria-label="${personalChatThreads.name}"`);
    expect(off).toMatch(/role="switch"[^>]*aria-checked="false"/);
    expect(on).not.toMatch(/role="switch"[^>]* disabled=""/);
  });

  it('cannot be changed on an integration the reader cannot change', () => {
    expect(render(true, false)).toMatch(/role="switch"[^>]* disabled=""/);
  });

  it('shows no switch until the setting is known', () => {
    const html = render(undefined);
    expect(html).toContain(personalChatThreads.name);
    expect(html).not.toContain('role="switch"');
  });

  it('saves the setting at the revision the page shows, with the antiforgery token', async () => {
    const calls: { method: string; path: string; csrf: string | null; body: unknown }[] = [];
    vi.stubGlobal('fetch', async (request: Request) => {
      calls.push({
        method: request.method,
        path: new URL(request.url).pathname,
        csrf: request.headers.get('X-Corfedo-CSRF'),
        body: await request.json(),
      });
      return new Response(JSON.stringify({ integration: entry, teams: { personalChatThreads: false } }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    });
    const saved = await changeTeamsIntegration(new SecurityScope(session, tenant, vi.fn()), entry, false);
    expect(saved.teams).toEqual({ personalChatThreads: false });
    expect(calls).toEqual([
      {
        method: 'POST',
        path: '/web-api/integrations/teams/installations/installation-1',
        csrf: 'csrf-test',
        body: { expectedRevision: '7', personalChatThreads: false },
      },
    ]);
  });
});
