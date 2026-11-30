import { describe, expect, it } from 'vitest';
import { linkCallback, linkFailure } from './links';
import { providers } from './providers';

describe('link callback', () => {
  it('completes an attempt named by its state', () => {
    expect(linkCallback({ state: '0B7C2E4A-1D2F-4A5B-8C9D-0E1F2A3B4C5D', code: 'abc' })).toEqual({
      kind: 'complete',
      attemptId: '0b7c2e4a-1d2f-4a5b-8c9d-0e1f2a3b4c5d',
      code: 'abc',
    });
  });
  it('treats a provider error as cancelled and anything else as invalid', () => {
    expect(linkCallback({ error: 'access_denied', state: '0b7c2e4a-1d2f-4a5b-8c9d-0e1f2a3b4c5d' })).toEqual({ kind: 'cancelled' });
    expect(linkCallback({ state: 'x', code: 'abc' })).toEqual({ kind: 'invalid' });
    expect(linkCallback({ state: '0b7c2e4a-1d2f-4a5b-8c9d-0e1f2a3b4c5d' })).toEqual({ kind: 'invalid' });
  });
});

describe('link failures', () => {
  it('uses the flow copy for an expired request', () => {
    expect(linkFailure('Expired', providers.Slack).detail).toBe('This link request expired. Ask again in Slack.');
    expect(linkFailure('OtherSession').title).toBe('Started somewhere else');
  });

  it('names where the account signs in and where to ask again, or the chat without a provider', () => {
    expect(linkFailure('IdentityMismatch', providers.Teams).detail).toBe(
      'You signed in to Microsoft with a different account than the one that asked. Ask again in Teams from the account you want to link.',
    );
    expect(linkFailure('IdentityMismatch', providers.Slack).detail).toBe(
      'You signed in to Slack with a different account than the one that asked. Ask again in Slack from the account you want to link.',
    );
    expect(linkFailure('Expired').detail).toBe('This link request expired. Ask again in the chat.');
  });
});
