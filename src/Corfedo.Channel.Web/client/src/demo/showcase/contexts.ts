import type {
  BrowserContext,
  BrowserContextData,
  BrowserContextResponses,
  BrowserContextsData,
  BrowserContextsResponses,
} from '../../api/generated';
import { get, type ExampleRoute } from '../example/client';
import { ago, days, exampleId } from './example';
import { axum, express, fastapi, leakcanary, nowInAndroid, okhttp, retrofit, starlette, tokio, tower, tracing } from './repositories';
import type { ExampleRepository } from './repositories';

/** The example workspace's contexts over the demo's repositories. */
function exampleContexts(): BrowserContext[] {
  const context = (
    n: number,
    name: string,
    description: string,
    created: number,
    changed: number,
    rows: ExampleRepository[],
  ): BrowserContext => ({
    context: {
      contextId: exampleId('a0c0d100', n),
      name,
      description,
      owner: 'Workspace',
      revision: '4',
      createdAt: ago(created * days),
      changedAt: ago(changed * days),
      repositoryCount: rows.length,
      manageable: true,
    },
    repositories: rows.map((row) => ({ ...row, provider: 'GitHub', forgeHost: 'github.com', status: 'Searchable' })),
  });
  return [
    context(1, 'Payments services', 'Checkout, ledger and fraud services with the libraries they share.', 190, 12, [
      axum,
      tower,
      express,
      tokio,
      tracing,
      fastapi,
      starlette,
    ]),
    context(2, 'Mobile apps', 'The Android app and the networking and diagnostics libraries it ships.', 160, 31, [
      nowInAndroid,
      okhttp,
      retrofit,
      leakcanary,
    ]),
  ];
}

export const contextRoutes = (): ExampleRoute[] => [
  get<BrowserContextsData, BrowserContextsResponses>('/web-api/contexts', () => ({ contexts: exampleContexts().map((x) => x.context) })),
  get<BrowserContextData, BrowserContextResponses>('/web-api/contexts/{contextId}', ({ path }) => {
    const entry = exampleContexts().find((x) => x.context.contextId === path.contextId);
    if (!entry) throw new Error('This context does not exist in the example workspace.');
    return entry;
  }),
];
