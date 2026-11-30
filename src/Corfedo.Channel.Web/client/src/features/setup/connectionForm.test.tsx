import { describe, expect, it } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import type { BrowserSignInConfiguration } from '../../api/generated';
import { ConnectionForm } from './ConnectionForm';
import { configurationOf, draftOf, newDraft } from './templates';

const restricted: BrowserSignInConfiguration = {
  issuer: 'https://login.microsoftonline.com/tenant/v2.0',
  clientId: 'client',
  scopes: ['openid', 'profile', 'email'],
  template: 'EntraId',
  subjectMapping: 'EntraObjectId',
  emailClaim: 'email',
  displayNameClaim: 'name',
  groupsClaim: 'groups',
  groupsClaimAbsent: 'Error',
  conditions: [
    { claim: 'groups', kind: 'Contains', value: 'engineering' },
    { claim: 'tid', kind: 'Equals', value: 'tenant' },
  ],
};

describe('sign-in connection form', () => {
  it('keeps the conditions of an edited connection, and saves none when anyone may join', () => {
    const draft = draftOf('Microsoft', restricted);
    expect(draft.restricted).toBe(true);
    expect(configurationOf(draft)).toEqual(restricted);
    expect(configurationOf({ ...draft, restricted: false }).conditions).toEqual([]);
    expect(configurationOf(draftOf('Microsoft', { ...restricted, conditions: [] }))).toEqual({ ...restricted, conditions: [] });
    expect(configurationOf(newDraft('Generic')).conditions).toEqual([]);
  });

  it('saves what a missing groups claim means only with a groups claim', () => {
    const draft = draftOf('Microsoft', restricted);
    expect(draft).toMatchObject({ groupsClaim: 'groups', groupsClaimAbsent: 'Error' });
    expect(configurationOf({ ...draft, groupsClaim: ' ' })).toMatchObject({ groupsClaim: null, groupsClaimAbsent: null });
    expect(configurationOf(newDraft('Generic'))).toMatchObject({ groupsClaim: null, groupsClaimAbsent: null });
  });

  it('opens an edited connection with its conditions under Only people who meet every condition, as setup and recovery use it', () => {
    const html = renderToStaticMarkup(
      <ConnectionForm initial={draftOf('Microsoft', restricted)} existing busy={false} submit={() => undefined} cancel={() => undefined} />,
    );
    expect(html).toMatch(/<button[^>]*role="radio"[^>]*aria-checked="true"[^>]*value="restricted"/);
    expect(html).toContain('value="engineering"');
    expect(html).toContain('value="tenant"');
  });
});
