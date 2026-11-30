import { useSyncExternalStore } from 'react';
import { onlineManager } from '@tanstack/react-query';

/**
 * Whether Corfedo can be reached. `offline`: the browser has no network.
 * `unreachable`: the network works but Corfedo does not answer; `retryAt` is when the next check runs and `wait` how long that wait is,
 * `checking` while one runs.
 */
export type Connection =
  { state: 'online' } | { state: 'offline' } | { state: 'unreachable'; retryAt?: number; wait?: number; checking: boolean };

export interface ConnectivityOptions {
  fetch?: typeof fetch;
  online?: () => boolean;
  now?: () => number;
  random?: () => number;
  setTimer?: (callback: () => void, milliseconds: number) => unknown;
  clearTimer?: (timer: unknown) => void;
}

/** Statuses a proxy or an unavailable Corfedo answers with; any other response shows that Corfedo is reachable. */
export const unreachableStatuses = [502, 503, 504];
// Check backoff bounds; each wait is jittered to between half and all of the current backoff.
const minimumDelay = 1_000,
  maximumDelay = 30_000,
  checkTimeout = 10_000;

/**
 * Tracks reachability. A request that gets no response or an unavailable status starts a check of the session address; only a failed
 * check reports the connection as lost, so one failing operation does not. While lost, checks repeat with backoff until one gets an
 * answer; any response in between ends the outage at once. A manual check that fails keeps the scheduled check, so trying now never makes
 * the wait longer.
 */
export class Connectivity {
  private current: Connection = { state: 'online' };
  private readonly listeners = new Set<() => void>();
  private timer: unknown;
  private pending: Promise<boolean> | undefined;
  private backoff = minimumDelay;
  // Advances when the state is settled outside a check, so a check that was already running does not overwrite it.
  private epoch = 0;
  private readonly request: typeof fetch;
  private readonly online: () => boolean;
  private readonly now: () => number;
  private readonly random: () => number;
  private readonly setTimer: (callback: () => void, milliseconds: number) => unknown;
  private readonly clearTimer: (timer: unknown) => void;

  constructor(options: ConnectivityOptions = {}) {
    this.request = options.fetch ?? ((input, init) => fetch(input, init));
    this.online = options.online ?? (() => navigator.onLine);
    this.now = options.now ?? Date.now;
    this.random = options.random ?? Math.random;
    this.setTimer = options.setTimer ?? ((callback, milliseconds) => window.setTimeout(callback, milliseconds));
    this.clearTimer = options.clearTimer ?? ((timer) => window.clearTimeout(timer as number));
  }

  snapshot = () => this.current;
  subscribe = (listener: () => void) => {
    this.listeners.add(listener);
    return () => {
      this.listeners.delete(listener);
    };
  };

  /** A request got no response or an unavailable status. */
  suspect() {
    if (this.current.state === 'online') void this.check();
  }
  /** A request got an answer. */
  answered() {
    if (this.current.state !== 'online') this.restore();
  }
  /** The browser lost its network: no checks run until it reports one again. */
  disconnected() {
    this.cancel();
    this.epoch++;
    this.set({ state: 'offline' });
  }
  /** The browser has a network again, or the person asked to try now. */
  retry() {
    void this.check(true);
  }
  /** Whether Corfedo answers now; it joins a check that is already running. */
  verify() {
    return this.check();
  }

  private check(manual = false): Promise<boolean> {
    this.pending ??= this.run(manual).finally(() => {
      this.pending = undefined;
    });
    return this.pending;
  }

  private async run(manual: boolean) {
    if (!this.online()) {
      this.disconnected();
      return false;
    }
    const epoch = this.epoch;
    if (this.current.state === 'unreachable') this.set({ ...this.current, checking: true });
    let reachable: boolean;
    try {
      const response = await this.request('/web-api/session', {
        credentials: 'same-origin',
        cache: 'no-store',
        signal: AbortSignal.timeout(checkTimeout),
      });
      reachable = !unreachableStatuses.includes(response.status);
    } catch {
      reachable = false;
    }
    if (epoch !== this.epoch) return this.current.state === 'online';
    if (reachable) {
      this.restore();
      return true;
    }
    if (!this.online()) {
      this.disconnected();
      return false;
    }
    if (manual && this.timer !== undefined && this.current.state === 'unreachable') {
      this.set({ ...this.current, checking: false });
      return false;
    }
    const wait = Math.round(this.backoff * (0.5 + this.random() / 2));
    this.backoff = Math.min(this.backoff * 2, maximumDelay);
    this.timer = this.setTimer(() => {
      this.timer = undefined;
      void this.check();
    }, wait);
    this.set({ state: 'unreachable', retryAt: this.now() + wait, wait, checking: false });
    return false;
  }

  private restore() {
    this.cancel();
    this.epoch++;
    this.backoff = minimumDelay;
    if (this.current.state !== 'online') this.set({ state: 'online' });
  }

  private cancel() {
    if (this.timer !== undefined) this.clearTimer(this.timer);
    this.timer = undefined;
  }

  private set(next: Connection) {
    this.current = next;
    this.listeners.forEach((listener) => listener());
  }
}

export const connectivity = new Connectivity();

export function useConnection() {
  return useSyncExternalStore(connectivity.subscribe, connectivity.snapshot);
}

/**
 * Follows the browser's network events and pauses queries while Corfedo cannot be reached: they continue, and stale ones refetch, once it
 * can. Mutations do not wait (`networkMode: 'always'` in the security scope), so a change is never sent later without the person.
 */
export function startConnectivity() {
  window.addEventListener('offline', () => connectivity.disconnected());
  window.addEventListener('online', () => connectivity.retry());
  if (!navigator.onLine) connectivity.disconnected();
  onlineManager.setEventListener((setOnline) => {
    const update = () => setOnline(connectivity.snapshot().state === 'online');
    update();
    return connectivity.subscribe(update);
  });
}
