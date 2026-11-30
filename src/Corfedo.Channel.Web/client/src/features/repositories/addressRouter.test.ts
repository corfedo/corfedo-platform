import { describe, expect, it } from 'vitest';
import { createMemoryHistory, createRootRoute, createRoute, createRouter } from '@tanstack/react-router';
import { repositoryRewrite } from './address';

// The repository routes' shape: one `repository` param with the tabs as child routes, under the address rewrite.
function router(url: string) {
  const root = createRootRoute();
  const repository = createRoute({ getParentRoute: () => root, path: '/repositories/$repository' });
  const overview = createRoute({ getParentRoute: () => repository, path: '/' });
  const code = createRoute({ getParentRoute: () => repository, path: '/code/$' });
  const security = createRoute({ getParentRoute: () => repository, path: '/security' });
  return createRouter({
    routeTree: root.addChildren([repository.addChildren([overview, code, security])]),
    rewrite: repositoryRewrite,
    history: createMemoryHistory({ initialEntries: [url] }),
  });
}

describe('repository address routing', () => {
  it('matches a readable address to the tab route with the whole name as the param', async () => {
    const r = router('/repositories/github.com/acme/api/-/code/src/-/main.rs?lines=3');
    await r.load();
    const match = r.state.matches[r.state.matches.length - 1];
    expect(match.routeId).toBe('/repositories/$repository/code/$');
    expect(match.params).toMatchObject({ repository: 'github.com/acme/api', _splat: 'src/-/main.rs' });
  });

  it('writes links as readable addresses', async () => {
    const r = router('/repositories/acme/api');
    await r.load();
    expect(r.state.matches[r.state.matches.length - 1].params).toMatchObject({ repository: 'acme/api' });
    expect(
      r.buildLocation({ to: '/repositories/$repository/code/$', params: { repository: 'acme/api', _splat: 'src/main.rs' } } as never)
        .publicHref,
    ).toBe('/repositories/acme/api/-/code/src/main.rs');
    expect(
      r.buildLocation({
        to: '/repositories/$repository/security',
        params: { repository: 'gitlab.com/acme/api' },
        search: { state: 'open' },
      } as never).publicHref,
    ).toBe('/repositories/gitlab.com/acme/api/-/security?state=open');
    expect(r.buildLocation({ to: '/repositories/$repository', params: { repository: 'acme/api' } } as never).publicHref).toBe(
      '/repositories/acme/api',
    );
  });

  it('keeps file paths with colons and backslashes through a link', async () => {
    for (const path of ['snapshots/Error: limit out of range.snap', 'src/a\\b.rs']) {
      const href = router('/repositories/acme/api').buildLocation({
        to: '/repositories/$repository/code/$',
        params: { repository: 'acme/api', _splat: path },
      } as never).publicHref;
      expect(href).not.toContain('\\');
      const r = router(href);
      await r.load();
      expect(r.state.matches[r.state.matches.length - 1].params).toMatchObject({ repository: 'acme/api', _splat: path });
    }
  });
});
