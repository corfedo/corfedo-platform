import { describe, expect, it } from 'vitest';
import { accountIdentity } from './account';

describe('accountIdentity', () => {
  it('uses the first and last word of the name', () => {
    expect(accountIdentity({ displayName: 'Ada Augusta King Lovelace', email: 'ada@example.com' })).toEqual({
      label: 'Ada Augusta King Lovelace',
      initials: 'AL',
    });
    expect(accountIdentity({ displayName: '  Demo visitor ' })).toEqual({ label: 'Demo visitor', initials: 'DV' });
    expect(accountIdentity({ displayName: 'łukasz' })).toEqual({ label: 'łukasz', initials: 'Ł' });
  });

  it('falls back to the email, then a generic label', () => {
    expect(accountIdentity({ displayName: ' ', email: 'ada@example.com' })).toEqual({ label: 'ada@example.com', initials: 'A' });
    expect(accountIdentity({ displayName: null, email: null })).toEqual({ label: 'Your account', initials: 'Me' });
  });
});
