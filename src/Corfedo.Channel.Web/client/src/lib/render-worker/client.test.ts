import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { RenderPool } from './client';
import type { JobRequest, PreloadRequest, WorkerReply, WorkerRequest } from './protocol';

class FakeWorker {
  onmessage: ((event: MessageEvent<WorkerReply>) => void) | null = null;
  onerror: ((event: ErrorEvent) => void) | null = null;
  readonly requests: JobRequest[] = [];
  readonly preloads: PreloadRequest[] = [];
  terminated = false;
  postMessage(request: WorkerRequest) {
    if ('preload' in request) this.preloads.push(request);
    else this.requests.push(request);
  }
  terminate() {
    this.terminated = true;
  }
  /** Answers the last request with tokens whose single entry is `value`. */
  answer(value: number) {
    const { id } = this.requests.at(-1)!;
    this.onmessage!({ data: { id, result: { index: Uint32Array.of(0, 0), flat: Uint32Array.of(value) } } } as MessageEvent<WorkerReply>);
  }
}

const job = (code: string) => ({ kind: 'tokens' as const, code, language: 'typescript' });
const value = (outcome: { result?: { flat: Uint32Array } }) => outcome.result?.flat[0];
const codes = (workers: FakeWorker[]) => workers.map((worker) => worker.requests.map((request) => (request.job as { code: string }).code));
/** Lets the pool dispatch the jobs requested so far. */
const dispatched = () => Promise.resolve();

describe('render pool', () => {
  let workers: FakeWorker[];
  let pool: RenderPool;
  beforeEach(() => {
    vi.useFakeTimers();
    vi.spyOn(console, 'error').mockImplementation(() => {});
    workers = [];
    pool = new RenderPool({
      createWorker: () => {
        const worker = new FakeWorker();
        workers.push(worker);
        return worker as unknown as Worker;
      },
      size: 2,
      timeLimit: 3_000,
      cacheSize: 2,
    });
  });
  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  it('queues the jobs requested together before dispatching them', async () => {
    pool.run(job('a'));
    pool.run(job('b'));
    expect(workers).toHaveLength(0);
    await dispatched();
    expect(codes(workers)).toEqual([['a'], ['b']]);
  });

  it('runs the shortest queued job first', async () => {
    for (const code of ['preview\n'.repeat(50), 'evidence\n'.repeat(10), 'one', 'two', 'three']) pool.run(job(code));
    await dispatched();
    expect(codes(workers)).toEqual([['one'], ['two']]);
    pool.run(job('x'));
    await dispatched();
    workers[0].answer(1);
    workers[1].answer(2);
    expect(codes(workers)).toEqual([
      ['one', 'x'],
      ['two', 'three'],
    ]);
    workers[0].answer(3);
    expect(workers[0].requests.at(-1)!.job).toEqual(job('evidence\n'.repeat(10)));
  });

  it('runs equally long jobs in request order on at most two workers', async () => {
    const first = pool.run(job('a')),
      second = pool.run(job('b')),
      third = pool.run(job('c'));
    await dispatched();
    expect(codes(workers)).toEqual([['a'], ['b']]);
    workers[1].answer(2);
    expect(workers[1].requests.at(-1)!.job).toEqual(job('c'));
    workers[0].answer(1);
    workers[1].answer(3);
    expect((await Promise.all([first, second, third])).map(value)).toEqual([1, 2, 3]);
  });

  it('drops a cancelled queued job and caches the result of a cancelled running job', async () => {
    const running = new AbortController(),
      queued = new AbortController();
    const first = pool.run(job('a'), running.signal);
    pool.run(job('b'));
    const third = pool.run(job('c'), queued.signal);
    await dispatched();
    queued.abort();
    running.abort();
    await expect(third).rejects.toThrow();
    await expect(first).rejects.toThrow();
    workers[0].answer(1);
    expect(workers.flatMap((worker) => worker.requests.map((request) => (request.job as { code: string }).code))).toEqual(['a', 'b']);
    expect(value(pool.lookup(job('a'))!)).toBe(1);
  });

  it('terminates a worker over the time limit, gives the queue to a new worker and runs the job again when requested again', async () => {
    const slow = pool.run(job('a'));
    pool.run(job('b'));
    const next = pool.run(job('c'));
    await dispatched();
    vi.advanceTimersByTime(2_999);
    expect(workers[0].terminated).toBe(false);
    vi.advanceTimersByTime(1);
    expect(await slow).toEqual({ result: undefined });
    expect(workers.map((worker) => worker.terminated)).toEqual([true, true, false]);
    expect(workers[2].requests[0].job).toEqual(job('c'));
    workers[2].answer(3);
    expect(value(await next)).toBe(3);
    expect(pool.lookup(job('a'))).toBeUndefined();
    const again = pool.run(job('a'));
    await dispatched();
    workers[2].answer(1);
    expect(value(await again)).toBe(1);
  });

  it('settles a job that fails in the worker without a result', async () => {
    const failed = pool.run(job('a'));
    await dispatched();
    workers[0].onmessage!({ data: { id: workers[0].requests[0].id, error: 'Error: no grammar' } } as MessageEvent<WorkerReply>);
    expect(await failed).toEqual({ result: undefined });
    expect(workers[0].terminated).toBe(false);
  });

  it('returns cached outcomes without running the job again and evicts the oldest', async () => {
    for (const [code, result] of [
      ['a', 1],
      ['b', 2],
      ['c', 3],
    ] as const) {
      const run = pool.run(job(code));
      await dispatched();
      workers[0].answer(result);
      await run;
    }
    expect(pool.lookup(job('a'))).toBeUndefined();
    expect(value(await pool.run(job('c')))).toBe(3);
    expect(workers[0].requests).toHaveLength(3);
  });

  it('preloads one worker with the document formatter, which the first job then uses', async () => {
    pool.preload();
    pool.preload();
    expect(workers).toHaveLength(1);
    expect(workers[0].preloads).toEqual([{ preload: 'document' }]);
    expect(workers[0].requests).toHaveLength(0);
    const first = pool.run(job('a'));
    await dispatched();
    expect(workers).toHaveLength(1);
    workers[0].answer(1);
    expect(value(await first)).toBe(1);
  });

  it('leaves the worker to the first job when the preload cannot start one', async () => {
    let fail = true;
    const created: FakeWorker[] = [];
    const failing = new RenderPool({
      createWorker: () => {
        if (fail) throw new Error('blocked');
        const worker = new FakeWorker();
        created.push(worker);
        return worker as unknown as Worker;
      },
      size: 2,
      timeLimit: 3_000,
      cacheSize: 2,
    });
    failing.preload();
    fail = false;
    const first = failing.run(job('a'));
    await dispatched();
    created[0].answer(1);
    expect(value(await first)).toBe(1);
  });
});
