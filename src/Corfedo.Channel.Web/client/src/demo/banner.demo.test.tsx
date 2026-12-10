import { describe, expect, it, vi } from 'vitest';
import type { ReactNode } from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRootRoute, createRouter, RouterProvider } from '@tanstack/react-router';
import type { BrowserRepositoryDirectorySummary, BrowserSession } from '../api/generated';
import { ScopeContext } from '../app/context';
import { repositoryKeys } from '../features/repositories/data/queries';
import { AboutDemoContent, DemoBanner } from './DemoBanner';
import { demoLinks } from './demo';
import { exampleScope } from './example/scope';

const session = { actorId: 'visitor', securityContext: 'session:1', antiforgeryToken: 'csrf', tenantId: 'demo' } as BrowserSession;

async function render(component: () => ReactNode, summary?: BrowserRepositoryDirectorySummary) {
  const scope = exampleScope(session, vi.fn());
  if (summary) scope.queries.setQueryData(repositoryKeys.summary(scope), summary);
  const router = createRouter({
    routeTree: createRootRoute({ component }),
    history: createMemoryHistory({ initialEntries: ['/'] }),
    context: { session },
  });
  await router.load();
  return renderToStaticMarkup(
    <ScopeContext.Provider value={scope}>
      <QueryClientProvider client={scope.queries}>
        <RouterProvider router={router} />
      </QueryClientProvider>
    </ScopeContext.Provider>,
  );
}

describe('demo banner', () => {
  it('says what Corfedo is with the number of searchable repositories', async () => {
    const summary = {
      total: '1210',
      statuses: [
        { status: 'Searchable', repositories: '1208' },
        { status: 'NotIndexed', repositories: '2' },
      ],
    } as BrowserRepositoryDirectorySummary;
    const html = await render(() => <DemoBanner />, summary);
    expect(html).toContain('Corfedo demo: code search and AI answers across 1,208 open-source repositories.');
    for (const label of ['About this demo', 'Docs', 'Contact us', 'Privacy choices']) expect(html).toContain(label);
  });

  it('leaves the number out until the repositories are counted', async () => {
    expect(await render(() => <DemoBanner />)).toContain('Corfedo demo: code search and AI answers across open-source repositories.');
  });

  it('offers the pages to start on and where to read more in About this demo', async () => {
    const html = await render(() => <AboutDemoContent />);
    expect(html).toContain('Corfedo is self-hosted code search and AI answers across all your company’s repositories.');
    for (const href of ['/', '/search', '/security', demoLinks.about, demoLinks.selfHosting, demoLinks.docs, demoLinks.contact])
      expect(html).toContain(`href="${href}"`);
  });
});
