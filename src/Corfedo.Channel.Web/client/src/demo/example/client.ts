import { createClient } from '../../api/generated/client';
import { browserClient } from '../../api/http';

/** The generated `*Data` type of a Web API operation: its URL template, path parameters and query. */
type OperationData = { url: string; path?: unknown; query?: unknown };
type Keys<T> = [NonNullable<T>] extends [never] ? never : keyof NonNullable<T> & string;

/** The query string of a request, read by the operation's query parameter names. */
export class ExampleQuery<K extends string> {
  constructor(readonly params: URLSearchParams) {}
  /** The parameter's value; an empty value reads as absent. */
  text(name: K) {
    return this.params.get(name) || undefined;
  }
  /** Every value of a repeated parameter. */
  all(name: K) {
    return this.params.getAll(name);
  }
  number(name: K) {
    const value = Number(this.params.get(name));
    return Number.isFinite(value) && value > 0 ? value : undefined;
  }
}

export type ExampleRequest<D extends OperationData, T> = {
  path: Record<Keys<D['path']>, string>;
  query: ExampleQuery<Keys<D['query']>>;
  /** The live Web API's answer to the request, with `query` in place of its query string when given. */
  live: (query?: URLSearchParams) => Promise<T>;
};

/** A read the example workspace answers; only a live read the Web API takes as POST has another method than GET. */
export type ExampleRoute = {
  method: 'GET' | 'POST';
  template: string;
  pattern: RegExp;
  names: string[];
  handle: (request: ExampleRequest<OperationData, unknown>) => unknown;
};

/**
 * A GET route of the operation `D` whose handler answers with its 200 response `R[200]`. An exception thrown by the handler answers 404, as
 * the Web API does for an object the workspace does not hold.
 */
export function get<D extends OperationData, R extends { 200: unknown }>(
  url: D['url'],
  handle: (request: ExampleRequest<D, R[200]>) => R[200] | Promise<R[200]>,
): ExampleRoute {
  const names = [...url.matchAll(/\{(\w+)\}/g)].map((match) => match[1]!);
  const pattern = new RegExp(`^${url.replace(/[.*+?^$()|[\]\\]/g, '\\$&').replace(/\\?\{\w+\\?\}/g, '([^/]+)')}$`);
  return { method: 'GET', template: url, pattern, names, handle: handle as ExampleRoute['handle'] };
}

/**
 * A route the live Web API answers: a read of the real installation that example pages show, such as its repositories. `method` is POST
 * for a read whose request is a body, such as a module explanation.
 */
export function live<D extends OperationData>(url: D['url'], method: ExampleRoute['method'] = 'GET'): ExampleRoute {
  return { ...get<D, { 200: unknown }>(url, (request) => request.live()), method };
}

/** `rows` from the request's `cursor`, at most `limit` of them, with the cursor of the next page. */
export function paged<T>(rows: T[], query: ExampleQuery<string>, limit = 50) {
  const start = Number(query.text('cursor') ?? 0) || 0;
  const size = query.number('limit') ?? limit;
  const next = start + size < rows.length ? String(start + size) : undefined;
  return { rows: rows.slice(start, start + size), nextCursor: next };
}

/** A failed live answer, passed on unchanged. */
class LiveFailure {
  constructor(readonly response: Response) {}
}

const json = (status: number, body: unknown) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

/**
 * The `fetch` of an example client: GET and HEAD requests and the live POST reads are answered by `routes`, other requests are refused with
 * 403 and `refusal`, and a read without a route answers 404 (reported in development). Routes with fewer path parameters are tried first, so
 * `/repositories/summary` wins over `/repositories/{repositoryId}`.
 */
export function exampleFetch(routes: ExampleRoute[], refusal: string, liveFetch: typeof fetch = (request) => globalThis.fetch(request)) {
  const ordered = routes.toSorted((a, b) => a.names.length - b.names.length);
  return async (request: Request): Promise<Response> => {
    const method = request.method === 'HEAD' ? 'GET' : request.method;
    const url = new URL(request.url);
    if (method !== 'GET' && !ordered.some((route) => route.method === method && route.pattern.test(url.pathname)))
      return json(403, { error: 'example_read_only', message: refusal });
    for (const route of ordered) {
      const match = route.method === method && route.pattern.exec(url.pathname);
      if (!match) continue;
      const path = Object.fromEntries(route.names.map((name, n) => [name, decodeURIComponent(match[n + 1]!)]));
      const forward = async (query?: URLSearchParams) => {
        const target = new URL(url);
        if (query) target.search = query.toString();
        const response = await liveFetch(new Request(target, request));
        if (!response.ok) throw new LiveFailure(response);
        return response.json() as Promise<unknown>;
      };
      try {
        return json(200, await route.handle({ path, query: new ExampleQuery(url.searchParams), live: forward }));
      } catch (error) {
        if (error instanceof LiveFailure) return error.response;
        return json(404, { error: 'not_found', message: 'This does not exist in the example workspace.' });
      }
    }
    if (import.meta.env.DEV) console.warn(`The example workspace has no route for ${request.method} ${url.pathname}.`);
    return json(404, { error: 'not_found', message: 'The example workspace does not show this.' });
  };
}

/** An API client whose requests `routes` answer; it shares the Web API client's address and request settings. */
export function exampleClient(routes: ExampleRoute[], refusal: string, liveFetch?: typeof fetch) {
  const { baseUrl, credentials, cache } = browserClient.getConfig();
  return createClient({ baseUrl, credentials, cache, fetch: exampleFetch(routes, refusal, liveFetch) as typeof fetch });
}
