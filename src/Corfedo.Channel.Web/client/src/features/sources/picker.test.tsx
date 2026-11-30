import { describe, expect, it } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import { createMemoryHistory, createRootRoute, createRoute, createRouter, RouterProvider } from '@tanstack/react-router';
import { sourceOptions } from './options';
import { SourceOptionTiles } from './SourcePickerPage';

describe('source picker', () => {
  it('links each tile to its setup page in the order of the options', async () => {
    const root = createRootRoute();
    const picker = createRoute({ getParentRoute: () => root, path: '/settings/sources/new', component: () => <SourceOptionTiles /> });
    const router = createRouter({
      routeTree: root.addChildren([picker]),
      history: createMemoryHistory({ initialEntries: ['/settings/sources/new'] }),
    });
    await router.load();
    const html = renderToStaticMarkup(<RouterProvider router={router} />);
    const links = [...html.matchAll(/<a [^>]*href="([^"]+)"/g)].map((match) => match[1]);
    expect(links).toEqual(sourceOptions.map((item) => `/settings/sources/new/${item.id}`));
  });
});
