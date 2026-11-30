import { expect, it } from 'vitest';
import { nameFailure, responseData, retryable, revisionChanged, BrowserError, NetworkError } from './http';

it('preserves HTTP errors and handles a missing response without inventing success', async () => {
  const correlation = '6f1c2b0e-8d47-4a3e-9c11-2f5d7e8a9b01';
  await expect(
    responseData(
      Promise.resolve({
        response: new Response(null, { status: 409, headers: { 'X-Correlation-ID': correlation } }),
        error: { error: 'conflict', message: 'Refresh access.' },
      }),
    ),
  ).rejects.toMatchObject({ status: 409, code: 'conflict', message: 'Refresh access.', correlationId: correlation });
  await expect(responseData(Promise.resolve({ error: new TypeError('network unavailable') }))).rejects.toMatchObject({
    unconfirmed: false,
  });
  expect(await responseData(Promise.resolve({ data: undefined, response: new Response(null, { status: 204 }) }))).toBeUndefined();
  expect(new BrowserError(403, 'denied', 'No access')).toBeInstanceOf(Error);
});

it('marks a write sent without a response as unconfirmed, keeps aborts and retries only transient read failures', async () => {
  const lost = (method: string) =>
    responseData(Promise.resolve({ error: new TypeError('Failed to fetch'), request: new Request('https://corfedo.test/x', { method }) }));
  await expect(lost('POST')).rejects.toMatchObject({ unconfirmed: true });
  await expect(lost('GET')).rejects.toMatchObject({ unconfirmed: false });
  const abort = new DOMException('Left the page.', 'AbortError');
  await expect(
    responseData(Promise.resolve({ error: abort, request: new Request('https://corfedo.test/x', { method: 'POST' }) })),
  ).rejects.toBe(abort);
  expect(
    [
      new NetworkError(false),
      new BrowserError(503, 'unavailable', 'Down'),
      new NetworkError(true),
      new BrowserError(409, 'conflict', 'Changed'),
      new BrowserError(429, 'rate_limited', 'Slow down'),
    ].map(retryable),
  ).toEqual([true, true, false, false, false]);
});

it('shows a taken name at the name field and any other failure below the fields', () => {
  const taken = new BrowserError(409, 'already_exists', 'A context named "Backend" already exists.');
  const stale = new BrowserError(409, 'revision_changed', 'The context changed.');
  expect(nameFailure(taken)).toEqual({ name: 'A context named "Backend" already exists.' });
  expect(nameFailure(stale)).toEqual({ other: stale });
  expect(nameFailure(null)).toEqual({ other: undefined });
  expect([stale, taken, new BrowserError(409, 'conflict', 'Refused')].map(revisionChanged)).toEqual([true, false, false]);
});
