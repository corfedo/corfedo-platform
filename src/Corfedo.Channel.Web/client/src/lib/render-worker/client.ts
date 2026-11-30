import type { FileTokens } from '@/lib/syntax/roleTokens';
import type { RenderJob, RenderResult, WorkerReply, WorkerRequest } from './protocol';

export type RenderPoolOptions = {
  createWorker: () => Worker;
  /** Workers running at most at once. */
  size: number;
  /** Milliseconds a job may run before its worker is terminated and the job fails. */
  timeLimit: number;
  /** Outcomes kept, by job kind and content; the oldest is evicted first. */
  cacheSize: number;
};

/** A job's outcome: its result, or undefined when it failed or ran out of time and the content stays unformatted. */
export type RenderOutcome<J extends RenderJob> = { result: RenderResult<J> | undefined };

type Pending = { id: number; job: RenderJob; key: string; size: number; resolve: (result: unknown) => void; cancelled: boolean };
type Slot = { worker: Worker; running?: Pending; timer?: ReturnType<typeof setTimeout> };

/** A job's cache key: its kind and content. */
export const renderJobKey = (job: RenderJob) =>
  job.kind === 'tokens' ? `tokens\n${job.language}\n${job.code}` : `${job.kind}\n${job.text}`;

/**
 * Runs render jobs on a few shared workers, created on first use or by `preload`. Jobs requested together are queued before any starts (dispatch runs on a
 * microtask), and a free worker takes the shortest queued job by content length, equal lengths in request order, so snippets do not wait
 * behind a document. A cancelled queued job is dropped; a cancelled running job finishes and only its outcome is cached. A job over the
 * time limit terminates its worker, and a new worker takes the remaining queue; its failure is not cached, so the next request for the
 * same content runs again (a first job also waits for the worker's libraries and grammar to load).
 */
export class RenderPool {
  private readonly queue: Pending[] = [];
  private readonly slots: Slot[] = [];
  private readonly outcomes = new Map<string, { result: unknown }>();
  private nextId = 0;
  private scheduled = false;

  constructor(private readonly options: RenderPoolOptions) {}

  /** The cached outcome of `job`, if it ran before. */
  lookup<J extends RenderJob>(job: J): RenderOutcome<J> | undefined {
    return this.outcomes.get(renderJobKey(job)) as RenderOutcome<J> | undefined;
  }

  /**
   * Starts a worker before the first job and loads the document formatter in it, so a first document does not wait for the formatter's
   * code. Nothing happens when the pool has a worker already; a worker that cannot start is left for the first job to report.
   */
  preload() {
    if (this.slots.length || this.options.size < 1) return;
    try {
      this.spawn().worker.postMessage({ preload: 'document' } satisfies WorkerRequest);
    } catch {
      /* The first job starts a worker again. */
    }
  }

  /** Runs `job`, or returns its cached outcome. Rejects with the signal's reason when `signal` aborts first. */
  run<J extends RenderJob>(job: J, signal?: AbortSignal): Promise<RenderOutcome<J>> {
    const known = this.lookup(job);
    if (known) return Promise.resolve(known);
    if (signal?.aborted) return Promise.reject(signal.reason);
    return new Promise((resolve, reject) => {
      const size = job.kind === 'tokens' ? job.code.length : job.text.length;
      const pending: Pending = {
        id: this.nextId++,
        job,
        key: renderJobKey(job),
        size,
        resolve: resolve as (result: unknown) => void,
        cancelled: false,
      };
      signal?.addEventListener(
        'abort',
        () => {
          pending.cancelled = true;
          const queued = this.queue.indexOf(pending);
          if (queued >= 0) this.queue.splice(queued, 1);
          reject(signal.reason);
        },
        { once: true },
      );
      this.queue.push(pending);
      if (this.scheduled) return;
      this.scheduled = true;
      queueMicrotask(() => {
        this.scheduled = false;
        this.pump();
      });
    });
  }

  private pump() {
    while (this.queue.length) {
      const slot = this.slots.find((candidate) => !candidate.running) ?? (this.slots.length < this.options.size ? this.spawn() : undefined);
      if (!slot) return;
      let shortest = 0;
      this.queue.forEach((candidate, index) => {
        if (candidate.size < this.queue[shortest].size) shortest = index;
      });
      const pending = this.queue.splice(shortest, 1)[0];
      slot.running = pending;
      slot.timer = setTimeout(() => this.finish(slot, undefined, true, false), this.options.timeLimit);
      slot.worker.postMessage({ id: pending.id, job: pending.job } satisfies WorkerRequest);
    }
  }

  private spawn(): Slot {
    const slot: Slot = { worker: this.options.createWorker() };
    slot.worker.onmessage = ({ data }: MessageEvent<WorkerReply>) => {
      if (data.id !== slot.running?.id) return;
      if ('error' in data) console.error(`Rendering failed (${slot.running.job.kind})`, data.error);
      this.finish(slot, 'result' in data ? data.result : undefined, false);
    };
    // A result the page cannot receive (a structured clone failure) fails its job.
    slot.worker.onmessageerror = () => {
      console.error(`Rendering failed (${slot.running?.job.kind})`, 'The result could not be received');
      this.finish(slot, undefined, false);
    };
    slot.worker.onerror = (event) => {
      event.preventDefault();
      console.error('The render worker failed', event.message);
      this.finish(slot, undefined, true);
    };
    this.slots.push(slot);
    return slot;
  }

  /** Settles the slot's running job with `result` (undefined for a failure); `stop` terminates the slot's worker. */
  private finish(slot: Slot, result: unknown, stop: boolean, cache = true) {
    const pending = slot.running;
    clearTimeout(slot.timer);
    slot.running = slot.timer = undefined;
    if (stop) {
      slot.worker.terminate();
      this.slots.splice(this.slots.indexOf(slot), 1);
    }
    if (pending) {
      const outcome = { result };
      if (cache) {
        if (this.outcomes.size >= this.options.cacheSize) this.outcomes.delete(this.outcomes.keys().next().value!);
        this.outcomes.set(pending.key, outcome);
      }
      if (!pending.cancelled) pending.resolve(outcome);
    }
    this.pump();
  }
}

const createRenderWorker = () => new Worker(new URL('./render.worker.ts', import.meta.url), { type: 'module' });

/** The pool for snippets and documents: two workers, 3 s per job, 200 cached outcomes. */
export const renderPool = new RenderPool({ createWorker: createRenderWorker, size: 2, timeLimit: 3_000, cacheSize: 200 });

/**
 * Tokenizes a whole file in an engine language label that has a grammar on a dedicated worker, without a time limit. `onChunk` runs after
 * each chunk is added to `tokens`. Returns a function that stops the work.
 */
export function tokenizeFile(code: string, language: string, tokens: FileTokens, onChunk: () => void): () => void {
  const worker = createRenderWorker();
  worker.onmessage = ({ data }: MessageEvent<WorkerReply>) => {
    if ('error' in data) {
      console.error(`Syntax highlighting failed for ${language}`, data.error);
      worker.terminate();
    } else if ('done' in data) worker.terminate();
    else if ('chunk' in data) {
      tokens.add(data.chunk);
      onChunk();
    }
  };
  worker.postMessage({ id: 0, job: { kind: 'fileTokens', code, language } } satisfies WorkerRequest);
  return () => worker.terminate();
}
