import { expect, it } from 'vitest';
import { Connectivity, type Connection } from './connectivity';

function harness(statuses: (number | 'error')[], online = { value: true }) {
  const timers: { callback: () => void; milliseconds: number }[] = [];
  const requests: string[] = [];
  const pending: ((response: Response) => void)[] = [];
  const connectivity = new Connectivity({
    fetch: async (input) => {
      requests.push(String(input));
      const status = statuses.shift();
      if (status === 'error') throw new TypeError('Failed to fetch');
      if (status === undefined) return new Promise<Response>((resolve) => pending.push(resolve));
      return new Response(null, { status });
    },
    online: () => online.value,
    now: () => 1_000,
    random: () => 1,
    setTimer: (callback, milliseconds) => {
      timers.push({ callback, milliseconds });
      return timers.length;
    },
    clearTimer: (timer) => {
      timers[(timer as number) - 1].callback = () => {};
    },
  });
  const states: Connection[] = [];
  connectivity.subscribe(() => states.push(connectivity.snapshot()));
  return { connectivity, timers, requests, pending, states };
}

it('stays online when a suspected failure is answered by the check, and only checks once at a time', async () => {
  const { connectivity, requests, states } = harness([401]);
  connectivity.suspect();
  connectivity.suspect();
  expect(await connectivity.verify()).toBe(true);
  expect(requests).toEqual(['/web-api/session']);
  expect(states).toEqual([]);
});

it('reports Corfedo as unreachable, checks again with doubling backoff and recovers on the first answer', async () => {
  const { connectivity, timers, states } = harness(['error', 502, 503, 200]);
  expect(await connectivity.verify()).toBe(false);
  expect(connectivity.snapshot()).toEqual({ state: 'unreachable', retryAt: 2_000, wait: 1_000, checking: false });
  timers[0].callback();
  await connectivity.verify();
  timers[1].callback();
  await connectivity.verify();
  expect(timers.map((timer) => timer.milliseconds)).toEqual([1_000, 2_000, 4_000]);
  timers[2].callback();
  expect(await connectivity.verify()).toBe(true);
  expect(states.at(-1)).toEqual({ state: 'online' });
});

it('ends an outage when another request is answered, ignoring a check still in flight', async () => {
  const { connectivity, timers, pending } = harness(['error']);
  await connectivity.verify();
  connectivity.retry();
  connectivity.answered();
  expect(connectivity.snapshot()).toEqual({ state: 'online' });
  pending[0](new Response(null, { status: 503 }));
  await Promise.resolve();
  await Promise.resolve();
  expect(connectivity.snapshot()).toEqual({ state: 'online' });
  expect(timers).toHaveLength(1);
});

it('does not check while the browser has no network and checks when it has one again', async () => {
  const online = { value: false };
  const { connectivity, requests } = harness([200], online);
  expect(await connectivity.verify()).toBe(false);
  expect(connectivity.snapshot()).toEqual({ state: 'offline' });
  expect(requests).toEqual([]);
  online.value = true;
  connectivity.retry();
  expect(await connectivity.verify()).toBe(true);
  expect(connectivity.snapshot()).toEqual({ state: 'online' });
});

it('keeps the scheduled check when a manual check fails, so trying now does not make the wait longer', async () => {
  const { connectivity, timers } = harness(['error', 503, 503]);
  await connectivity.verify();
  timers[0].callback();
  await connectivity.verify();
  connectivity.retry();
  await connectivity.verify();
  expect(connectivity.snapshot()).toEqual({ state: 'unreachable', retryAt: 3_000, wait: 2_000, checking: false });
  expect(timers.map((timer) => timer.milliseconds)).toEqual([1_000, 2_000]);
});

it('keeps the scheduled wait while a check runs', async () => {
  const { connectivity, timers, states } = harness(['error']);
  await connectivity.verify();
  timers[0].callback();
  expect(states.at(-1)).toEqual({ state: 'unreachable', retryAt: 2_000, wait: 1_000, checking: true });
});
