import { describe, expect, it, vi } from 'vitest';
import type { BrowserSession } from '../api/generated';
import { browserClient } from '../api/http';
import { SecurityScope } from './security';
import { offered, writeAction } from './writeAction';

const allowed = { allowed: true } as const;

describe('write action', () => {
  it('is enabled with the permission', () =>
    expect(writeAction(allowed, ['GroupsRead', 'GroupsWrite'], 'GroupsWrite')).toEqual({ disabled: false }));

  it('is disabled without a reason and not offered when the actor lacks the permission', () => {
    const action = writeAction(allowed, ['GroupsRead'], 'GroupsWrite');
    expect(action).toEqual({ disabled: true });
    expect(offered(action)).toBe(false);
  });

  it('is disabled while the permissions are not known', () =>
    expect(writeAction(allowed, undefined, 'GroupsWrite')).toEqual({ disabled: true }));

  it('is enabled without a permission to check', () => expect(writeAction(allowed, undefined)).toEqual({ disabled: false }));

  it('is disabled with the reason, and still offered, in a scope that refuses writes', () => {
    const action = writeAction({ allowed: false, reason: 'Read-only.' }, ['GroupsWrite'], 'GroupsWrite');
    expect(action).toEqual({ disabled: true, reason: 'Read-only.' });
    expect(offered(action)).toBe(true);
  });

  it('is allowed by a scope with the default options, which reads and writes through the Web API', () => {
    const session = { actorId: 'actor', securityContext: 'session:1', antiforgeryToken: 'csrf' } as BrowserSession;
    const scope = new SecurityScope(session, { tenantId: 'tenant', name: 'Acme', origin: 'https://acme.test' }, vi.fn());
    expect(scope.writes).toEqual({ allowed: true });
    expect(scope.client).toBe(browserClient);
  });
});
