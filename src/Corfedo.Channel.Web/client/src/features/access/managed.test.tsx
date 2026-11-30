import { describe, expect, it } from 'vitest';
import { renderToStaticMarkup } from 'react-dom/server';
import type { BrowserMemberDirectory } from '../../api/generated';
import { directoryLabel, MemberStatus } from './managed';

const text = (html: string) =>
  html
    .replace(/<\/span>/g, '|')
    .replace(/<[^>]+>/g, '')
    .split('|')
    .filter(Boolean);
const okta: BrowserMemberDirectory = { directoryId: 'd', connectionId: 'c', connectionName: 'Acme', preset: 'Okta' };

describe('member status', () => {
  it('shows Active only with access and a badge for each condition that keeps the member out', () => {
    expect(text(renderToStaticMarkup(<MemberStatus status={['Active']} />))).toEqual(['Active']);
    expect(
      text(renderToStaticMarkup(<MemberStatus status={['Suspended', 'DirectoryDeactivated', 'AccountDisabled']} managing={okta} />)),
    ).toEqual(['Suspended in Corfedo', 'Deactivated in Okta', 'Account disabled']);
    expect(text(renderToStaticMarkup(<MemberStatus status={['Suspended', 'NotProvisioned']} />))).toEqual(['Suspended', 'Not provisioned']);
    expect(text(renderToStaticMarkup(<MemberStatus status={['Active']} restrictionsOnly />))).toEqual([]);
  });
});

describe('directory label', () => {
  it('names the provider unless the connection name already carries it', () => {
    expect(directoryLabel(okta)).toBe('Acme (Okta)');
    expect(directoryLabel({ ...okta, connectionName: 'okta' })).toBe('okta');
    expect(directoryLabel({ ...okta, connectionName: 'Okta Workforce' })).toBe('Okta Workforce');
    expect(directoryLabel({ ...okta, connectionName: 'Entra ID', preset: 'EntraId' })).toBe('Entra ID');
    expect(directoryLabel({ ...okta, connectionName: 'Acme SSO', preset: 'Generic' })).toBe('Acme SSO');
  });
});
