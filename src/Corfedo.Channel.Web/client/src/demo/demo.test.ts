import { describe, expect, it } from 'vitest';
import { automaticSignIn } from './demo';

const signIn = {
  name: 'Demo',
  methods: [
    { connectionId: '0b6f5c64-0f3c-4a35-9a3f-3c3c0a4b1d11', label: 'Demo', kind: 'Oidc' as const },
    { connectionId: '7d0c8f0e-55a8-4a43-8a5e-2f0e8f1a6b22', label: 'Operator', kind: 'Oidc' as const },
  ],
};

describe('automatic sign-in', () => {
  it('starts the login of the first, preferred method with the current page as the return path', () =>
    expect(automaticSignIn(signIn, undefined, '/search?q=spawn')).toBe(
      '/web-api/login/0b6f5c64-0f3c-4a35-9a3f-3c3c0a4b1d11?returnUrl=%2Fsearch%3Fq%3Dspawn',
    ));

  it('stays on the sign-in page after a failed sign-in', () => expect(automaticSignIn(signIn, 'refused', '/search')).toBeUndefined());

  it('stays on the sign-in page without a method', () =>
    expect(automaticSignIn({ name: 'Demo', methods: [] }, undefined, '/')).toBeUndefined());
});
