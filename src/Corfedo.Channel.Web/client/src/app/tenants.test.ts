import { describe, expect, it, vi } from 'vitest';
import type { BrowserSession } from '../api/generated';
import { currentWorkspace, rememberedWorkspace, rememberWorkspace, signInFailure, signInHref, testSignInFailure } from './tenants';

const a = { tenantId: 'tenant-a', name: 'A', origin: 'https://alpha.corfedo.test/' };
const b = { tenantId: 'tenant-b', name: 'B', origin: 'https://beta.corfedo.test/' };
const session: BrowserSession = {
  actorId: 'actor',
  sessionId: 'session',
  connectionId: 'connection',
  securityContext: 'session:1:1',
  expiresAt: '2030-01-01T00:00:00Z',
  singleTenant: false,
  tenantId: 'tenant-b',
  workspaces: [a, b],
  standing: 'Active',
  antiforgeryToken: 'csrf',
};

describe('workspace addressing', () => {
  it('finds the membership of the host workspace and none without access', () => {
    expect(currentWorkspace(session)).toBe(b);
    expect(currentWorkspace({ ...session, workspaces: [a] })).toBeUndefined();
    expect(currentWorkspace({ ...session, standing: 'DirectoryDeactivated' })).toBeUndefined();
  });
  it('builds a local sign-in path and remembers the finder value', () => {
    expect(signInHref('connection-x', '/settings?x=1#h')).toBe('/web-api/login/connection-x?returnUrl=%2Fsettings%3Fx%3D1%23h');
    const values = new Map<string, string>();
    vi.stubGlobal('window', {
      localStorage: { getItem: (key: string) => values.get(key) ?? null, setItem: (key: string, value: string) => values.set(key, value) },
    });
    try {
      expect(rememberedWorkspace()).toBe('');
      rememberWorkspace('acme');
      expect(rememberedWorkspace()).toBe('acme');
    } finally {
      vi.unstubAllGlobals();
    }
  });
  it('reads the reason a failed sign-in returned with and removes it from the path', () => {
    expect(signInFailure('/settings?tab=1&signin=unavailable#h')).toEqual({ reason: 'unavailable', path: '/settings?tab=1#h' });
    expect(signInFailure('/?signin=other')).toEqual({ reason: 'failed', path: '/' });
    expect(signInFailure('/?signin=groups')).toEqual({ reason: 'groups', path: '/' });
    expect(signInFailure('/search?q=x')).toEqual({ path: '/search?q=x' });
  });
  it('explains a failed test or verification sign-in to the administrator by reason', () => {
    expect(testSignInFailure('refused', 'test')).toEqual({
      title: 'The test sign-in did not complete',
      message:
        'The identity provider returned an error. ' +
        'Check that your account is assigned to the application and that the client ID is correct, then test again.',
    });
    expect(testSignInFailure('failed', 'test').message).toBe(
      'The sign-in did not complete. Check that the callback URL is registered exactly as shown, ' +
        'and that the issuer and client secret are correct, then test again.',
    );
    expect(testSignInFailure('unavailable', 'test').message).toBe(
      'The configuration changed while you were signing in. Test the current configuration.',
    );
    expect(testSignInFailure('refused', 'verification')).toMatchObject({
      title: 'The verification sign-in did not complete',
      message: expect.stringMatching(/then verify again\.$/),
    });
  });
});
