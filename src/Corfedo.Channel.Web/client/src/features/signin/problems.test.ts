import { describe, expect, it } from 'vitest';
import { formatDate, formatDateTime } from '../../lib/time';
import { lastRequest, occurrences, problemText } from './problems';

describe('provisioning problems', () => {
  it('names the provider and tells a user from a group', () => {
    expect(problemText({ cause: 'ServiceAccount', resourceKind: 'User' }, 'Okta')).toEqual({
      title: 'This identity belongs to a Corfedo service account.',
      hint: 'Remove it from the application in Okta.',
    });
    expect(problemText({ cause: 'ServiceAccount', resourceKind: 'Group' }, 'Okta')).toEqual({
      title: 'A member of this group is a Corfedo service account.',
      hint: 'Remove it from the group in Okta.',
    });
    expect(problemText({ cause: 'TooLarge', resourceKind: 'Group' }, 'Okta').hint).toBe(
      'Corfedo reads about 12,000 group members in one request. Split the group in Okta.',
    );
    expect(problemText({ cause: 'TooLarge', resourceKind: 'User' }, 'Okta').hint).toBe('Check the attribute mappings in Okta.');
  });

  it('gives Entra ID its own identity key hint', () => {
    expect(problemText({ cause: 'IdentityKeyMissing', resourceKind: 'User' }, 'EntraId').hint).toBe(
      'Map the object ID to externalId in the attribute mappings of Microsoft Entra ID.',
    );
    expect(problemText({ cause: 'IdentityKeyMissing', resourceKind: 'User' }, 'Authentik').hint).toBe(
      "Map the user's ID to externalId in Authentik.",
    );
  });

  it('calls a generic provider the identity provider', () => {
    expect(problemText({ cause: 'UserNameTaken', resourceKind: 'User' }, 'Generic').hint).toBe(
      'Two people in the identity provider have the same username. Change one of them.',
    );
    expect(problemText({ cause: 'ExternalIdTaken', resourceKind: 'User' }, 'Generic').hint).toBe(
      'The identity provider has two users for one person. Remove one of them.',
    );
  });

  it('says how often and when', () => {
    const now = Date.parse('2026-11-14T12:00:00Z');
    expect(occurrences({ count: 1, firstAt: '2026-11-13T11:18:00Z', lastAt: '2026-11-13T11:18:00Z' }, now)).toBe(
      `Once. ${formatDateTime('2026-11-13T11:18:00Z')}.`,
    );
    expect(occurrences({ count: '1400', firstAt: '2026-11-13T11:18:00Z', lastAt: '2026-11-14T11:48:00Z' }, now)).toBe(
      `1,400 times. Last 12 min. ago. First ${formatDate('2026-11-13T11:18:00Z')}.`,
    );
    expect(occurrences({ count: 2, firstAt: '2026-11-13T11:18:00Z', lastAt: '2026-11-14T11:59:50Z' }, now)).toMatch(
      /^2 times\. Last just now\./,
    );
  });

  it('shows the path under the directory address and the application of a staged user', () => {
    const url = 'https://corfedo.acme.example/scim/v2/a0c0b400-0000-0000-0000-000000000001/';
    expect(lastRequest({ method: 'PATCH', path: '/scim/v2/a0c0b400-0000-0000-0000-000000000001/Groups/g1' }, url)).toBe('PATCH Groups/g1');
    expect(lastRequest({ method: 'POST', path: '/elsewhere/Users' }, url)).toBe('POST /elsewhere/Users');
    expect(lastRequest({ method: 'APPLY', path: '' }, url)).toBe('Applying the staged user');
  });
});
