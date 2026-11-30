import { expect, it } from 'vitest';
import { unreachableMessage } from './ConnectionBanner';

it('reads Reconnecting… during short waits and counts down longer ones', () => {
  expect(unreachableMessage({ state: 'unreachable', retryAt: 3_000, wait: 2_000, checking: false }, 1_000, false)).toEqual({
    counting: false,
    text: 'Reconnecting…',
  });
  expect(unreachableMessage({ state: 'unreachable', retryAt: 9_000, wait: 8_000, checking: false }, 1_400, false).text).toBe(
    'Trying again in 8 s.',
  );
  expect(unreachableMessage({ state: 'unreachable', retryAt: 9_000, wait: 8_000, checking: false }, 2_600, false).text).toBe(
    'Trying again in 6 s.',
  );
});

it('never counts above the wait or below one second, and reads Reconnecting… once a check takes long', () => {
  const waiting = { state: 'unreachable', retryAt: 9_000, wait: 8_000, checking: false } as const;
  expect(unreachableMessage(waiting, 0, false).text).toBe('Trying again in 8 s.');
  expect(unreachableMessage({ ...waiting, checking: true }, 9_200, false).text).toBe('Trying again in 1 s.');
  expect(unreachableMessage({ ...waiting, checking: true }, 10_500, true).text).toBe('Reconnecting…');
});
