import { describe, expect, it } from 'vitest';
import type { BrowserGroupSummary } from '../../api/generated';
import { claimsOf, claimValues, clearsMembers, sourceLabel } from './memberSource';

const manual: BrowserGroupSummary = {
  groupId: 'group',
  name: 'Platform',
  memberCount: 3,
  revision: '2',
  tenantRoles: [],
  repositoryCount: 0,
  source: 'Manual',
};
const claims: BrowserGroupSummary = { ...manual, source: 'SignInClaims', sourceConnectionId: 'okta', sourceConnectionName: 'Okta' };

describe('group member source', () => {
  it('names where the members come from', () => {
    expect(sourceLabel(manual)).toBe('Manual');
    expect(sourceLabel(claims)).toBe('Sign-in via Okta');
  });

  it('reads one claim value per line, trimmed and without repeats', () =>
    expect(claimValues(' eng-platform \n\neng-sre\neng-platform\n')).toEqual(['eng-platform', 'eng-sre']));

  it('is incomplete without a connection or values', () => {
    expect(claimsOf({ claims: false, connectionId: '', values: '' })).toBeNull();
    expect(claimsOf({ claims: true, connectionId: '', values: 'eng' })).toBeUndefined();
    expect(claimsOf({ claims: true, connectionId: 'okta', values: ' \n' })).toBeUndefined();
    expect(claimsOf({ claims: true, connectionId: 'okta', values: 'eng' })).toEqual({ connectionId: 'okta', values: ['eng'] });
  });

  it('clears members as the server does: kept for manual and for values added to the same connection', () => {
    expect(clearsMembers(manual, [], { connectionId: 'okta', values: ['eng'] })).toBe(true);
    expect(clearsMembers(claims, ['eng'], null)).toBe(false);
    expect(clearsMembers(claims, ['eng'], { connectionId: 'okta', values: ['eng', 'eng-sre'] })).toBe(false);
    expect(clearsMembers(claims, ['eng', 'eng-sre'], { connectionId: 'okta', values: ['eng'] })).toBe(true);
    expect(clearsMembers(claims, ['eng'], { connectionId: 'entra', values: ['eng'] })).toBe(true);
  });
});
