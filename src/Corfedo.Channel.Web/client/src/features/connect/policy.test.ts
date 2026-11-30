import { describe, expect, it } from 'vitest';
import { BrowserError } from '../../api/http';
import { lifetimeOptions } from './ApiKeyForm';
import { creationBlock, keyAction, policyView, timeSpanDays } from './policy';

describe('personal API key policy', () => {
  it('reads .NET TimeSpan lifetimes as whole days', () => {
    expect(timeSpanDays('90.00:00:00')).toBe(90);
    expect(timeSpanDays('365.00:00:00.0000000')).toBe(365);
    expect(timeSpanDays('12:00:00')).toBe(1);
    expect(() => timeSpanDays('-1.00:00:00')).toThrow();
    expect(() => timeSpanDays('P90D')).toThrow();
  });

  it('derives the action state', () => {
    const data = { enabled: true, defaultLifetime: '90.00:00:00', maximumLifetime: '180.00:00:00' };
    expect(keyAction({ isPending: true, error: null })).toEqual({ kind: 'pending' });
    const error = new Error('down');
    expect(keyAction({ isPending: false, error })).toEqual({ kind: 'failed', error });
    expect(keyAction({ isPending: false, error: null, data: { ...data, enabled: false } })).toEqual({ kind: 'disabled' });
    expect(keyAction({ isPending: false, error: null, data })).toEqual({
      kind: 'available',
      policy: { enabled: true, defaultLifetimeDays: 90, maximumLifetimeDays: 180 },
    });
  });

  it('offers expiry presets and the default within the maximum', () => {
    expect(lifetimeOptions(policyView({ enabled: true, defaultLifetime: '45.00:00:00', maximumLifetime: '90.00:00:00' }))).toEqual([
      7, 30, 45, 90,
    ]);
    expect(lifetimeOptions({ enabled: true, defaultLifetimeDays: 5, maximumLifetimeDays: 5 })).toEqual([5]);
  });

  it('recognises the active-key limit and a policy that turned keys off', () => {
    expect(creationBlock(new BrowserError(409, 'conflict', 'The maximum number of active API keys has been reached.'))).toBe('limit');
    expect(creationBlock(new BrowserError(403, 'permission_denied', 'Personal API keys are disabled for this member.'))).toBe('disabled');
    expect(creationBlock(new BrowserError(400, 'invalid_argument', 'Bad expiry'))).toBeUndefined();
    expect(creationBlock(new Error('offline'))).toBeUndefined();
  });
});
