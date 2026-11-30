import { describe, expect, it, vi } from 'vitest';
import { accessKeys, BrowserSecurity, SecurityScope } from './security';
import type { BrowserSession } from '../api/generated';
import { BrowserError, NetworkError } from '../api/http';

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
const tenantA = { tenantId: 'tenant-a', name: 'A', origin: 'https://alpha.corfedo.test/' };
const tenantB = { tenantId: 'tenant-b', name: 'B', origin: 'https://beta.corfedo.test/' };
function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason: unknown) => void;
  const promise = new Promise<T>((yes, no) => {
    resolve = yes;
    reject = no;
  });
  return { promise, resolve, reject };
}
describe('protected browser lifetime', () => {
  it('aborts requests, removes cache and rejects a late response after tenant change', async () => {
    const security = new BrowserSecurity(session, vi.fn());
    const first = security.select(tenantA);
    first.queries.setQueryData(accessKeys.overview(first), { name: 'Private A' });
    const late = deferred<string>();
    let requestSignal!: AbortSignal;
    const request = first.run((signal) => {
      requestSignal = signal;
      return late.promise;
    });
    const rejected = expect(request).rejects.toMatchObject({ name: 'AbortError' });
    const second = security.select(tenantB);
    expect(requestSignal.aborted).toBe(true);
    expect(first.queries.getQueryCache().getAll()).toHaveLength(0);
    late.resolve('Private A');
    await rejected;
    expect(second.queries.getQueryCache().getAll()).toHaveLength(0);
    expect(second.queries).not.toBe(first.queries);
    security.dispose();
  });
  it('does not admit late mutation success or late authentication failures after logout', async () => {
    const lost = vi.fn();
    const scope = new SecurityScope(session, tenantA, lost);
    const lateMutation = deferred<string>();
    const success = vi.fn();
    const operation = scope.run(() => lateMutation.promise).then(success);
    const rejected = expect(operation).rejects.toMatchObject({ name: 'AbortError' });
    scope.dispose();
    lateMutation.resolve('secret result');
    await rejected;
    expect(success).not.toHaveBeenCalled();
    const another = new SecurityScope(session, tenantA, lost);
    const lateError = deferred<string>();
    const request = another.run(() => lateError.promise);
    const error = expect(request).rejects.toMatchObject({ name: 'AbortError' });
    another.dispose();
    lateError.reject(new BrowserError(401, 'unauthenticated', 'expired'));
    await error;
    expect(lost).not.toHaveBeenCalled();
  });
  it('deduplicates one query and invalidates it without retaining another tenant or session cache', async () => {
    const scope = new SecurityScope(session, tenantA, vi.fn());
    const ready = deferred<string>();
    const queryFn = vi.fn(() => scope.run(() => ready.promise));
    const options = { queryKey: accessKeys.overview(scope), queryFn };
    const first = scope.queries.fetchQuery(options);
    const second = scope.queries.fetchQuery(options);
    ready.resolve('A');
    expect(await first).toBe('A');
    expect(await second).toBe('A');
    expect(queryFn).toHaveBeenCalledTimes(1);
    await scope.queries.invalidateQueries({ queryKey: scope.key });
    await scope.queries.fetchQuery(options);
    expect(queryFn).toHaveBeenCalledTimes(2);
    const tenant = new SecurityScope(session, tenantB, vi.fn());
    const actor = new SecurityScope({ ...session, actorId: 'actor-b' }, tenantA, vi.fn());
    const revision = new SecurityScope({ ...session, securityContext: 'session-a:1:2' }, tenantA, vi.fn());
    expect(new Set([scope, tenant, actor, revision].map((x) => JSON.stringify(accessKeys.overview(x)))).size).toBe(4);
    for (const item of [scope, tenant, actor, revision]) item.dispose();
  });
  it('propagates query cancellation and current authentication loss', async () => {
    const lost = vi.fn();
    const scope = new SecurityScope(session, tenantA, lost);
    await expect(
      scope.run(async () => {
        throw new BrowserError(401, 'unauthenticated', 'expired');
      }),
    ).rejects.toBeInstanceOf(BrowserError);
    expect(lost).toHaveBeenCalledOnce();
    const controller = new AbortController();
    controller.abort();
    await expect(
      scope.run(async (signal) => {
        signal.throwIfAborted();
        return 'unreachable';
      }, controller.signal),
    ).rejects.toMatchObject({ name: 'AbortError' });
    scope.dispose();
  });
  it("reloads the scope's reads after a write whose outcome is unknown or whose object changed meanwhile, and not after a refused one", async () => {
    const scope = new BrowserSecurity(session, vi.fn()).select(tenantA);
    const invalidate = vi.spyOn(scope.queries, 'invalidateQueries');
    const write = (error: Error) =>
      scope.queries
        .getMutationCache()
        .build(scope.queries, { mutationFn: () => Promise.reject(error) })
        .execute(undefined)
        .catch(() => undefined);
    await write(new BrowserError(403, 'denied', 'No'));
    await write(new BrowserError(409, 'already_exists', 'A group with this name already exists.'));
    expect(invalidate).not.toHaveBeenCalled();
    await write(new NetworkError(true));
    expect(invalidate).toHaveBeenCalledWith({ queryKey: scope.key });
    invalidate.mockClear();
    await write(new BrowserError(409, 'revision_changed', 'This group changed.'));
    expect(invalidate).toHaveBeenCalledWith({ queryKey: scope.key });
  });
});
