import { describe, expect, it } from 'vitest';
import type { BrowserAuditEvent, BrowserAuditObject } from '../../api/generated';
import { objectName } from './model';
import { sentence } from './sentence';

const event = (action: string, patch: Partial<BrowserAuditEvent> = {}): BrowserAuditEvent => ({
  auditEventId: '01a0f759-9b80-7575-9b53-2c0ab723ba5f',
  createdAt: '2026-10-24T10:00:00Z',
  action,
  actorId: '00000000-0000-0000-0000-000000000001',
  actorName: 'Ada',
  actorIsSystem: false,
  source: 'Invocation',
  sourceName: '',
  channel: 'Browser',
  subject: { type: 'Tenant', key: 't', name: 'Acme' },
  references: [],
  ...patch,
});
const person = (name: string): BrowserAuditObject => ({ type: 'Actor', key: name, name });
const group: BrowserAuditObject = { type: 'Group', key: 'g', name: 'Payments' };
const repository: BrowserAuditObject = { type: 'Repository', key: '42', name: 'acme/billing' };
/** The sentence as text, with its note after a bar. */
const read = (entry: BrowserAuditEvent) => {
  const { parts, note } = sentence(entry);
  return [parts.map((part) => (typeof part === 'string' ? part : objectName(part))).join(' '), note].filter(Boolean).join(' | ');
};

describe('audit log sentences', () => {
  it('names the person a change was made to, from the references', () => {
    expect(read(event('group.member.added', { subject: group, references: [{ role: 'Member', object: person('Grace') }] }))).toBe(
      'Added Grace to Payments',
    );
    expect(read(event('group.member.removed', { subject: group, references: [{ role: 'Member', object: person('Grace') }] }))).toBe(
      'Removed Grace from Payments',
    );
    expect(
      read(
        event('grant.repository.added', {
          subject: repository,
          detail: { role: 'maintainer' },
          references: [{ role: 'Holder', object: group }],
        }),
      ),
    ).toBe('Gave Payments access to acme/billing | Maintainer');
  });

  it('says which way a spending limit moved, with the amounts as its note', () => {
    const limit = (from: number | null, to: number | null) =>
      read(
        event('ai.limits.changed', { detail: { actorOverride: { from, to } }, references: [{ role: 'Member', object: person('Grace') }] }),
      );
    expect(limit(300, 900)).toBe('Raised the monthly spending limit of Grace | $300 → $900');
    expect(limit(900, 300)).toBe('Lowered the monthly spending limit of Grace | $900 → $300');
    expect(limit(null, 300)).toBe('Set the monthly spending limit of Grace | None → $300');
    expect(limit(300, null)).toBe('Removed the monthly spending limit of Grace | $300 → None');
    expect(read(event('ai.limits.changed', { detail: { tenantMonthlyLimit: { from: 40000, to: 50000 } } }))).toBe(
      'Changed the spending limits | $40,000 → $50,000',
    );
  });

  it('gives a change its before and after and a dismissal its reason', () => {
    expect(read(event('membership.changed', { subject: person('Grace'), detail: { role: { from: 'member', to: 'administrator' } } }))).toBe(
      'Changed the role of Grace | Member → Administrator',
    );
    expect(read(event('membership.changed', { subject: person('Grace'), detail: { state: { from: 'active', to: 'suspended' } } }))).toBe(
      'Changed the membership of Grace | Active → Suspended',
    );
    expect(
      read(
        event('security.finding.dismissed', {
          subject: { type: 'Finding', key: '7' },
          detail: { reason: 'not_used' },
          references: [{ role: 'Repository', object: repository }],
        }),
      ),
    ).toBe('Dismissed a finding in acme/billing | Not used');
    expect(read(event('tenant.settings.network_addresses.changed', { detail: { from: 'shown', to: 'hidden' } }))).toBe(
      'Changed whether network addresses are shown | Shown → Hidden',
    );
  });

  it('names the sign-in method, and reads without one when the entry has none', () => {
    const okta: BrowserAuditObject = { type: 'SignInConnection', key: 'c', name: 'Okta' };
    expect(
      read(event('session.created', { subject: { type: 'Session', key: 's' }, references: [{ role: 'Connection', object: okta }] })),
    ).toBe('Signed in with Okta');
    expect(read(event('session.created', { subject: { type: 'Session', key: 's' } }))).toBe('Signed in');
  });

  it('tells signing out from a session ended for its owner', () => {
    const session = { type: 'Session' as const, key: 's' },
      owner = { role: 'Owner' as const, object: person('Grace') };
    expect(read(event('session.revoked', { subject: session, detail: { cause: 'signed_out' }, references: [owner] }))).toBe('Signed out');
    expect(read(event('session.revoked', { subject: session, detail: { cause: 'member_removed' }, references: [owner] }))).toBe(
      'Ended a session of Grace | Member removed',
    );
  });

  it('tells a disconnected app from a revoked API key', () => {
    const connection: BrowserAuditObject = { type: 'ClientConnection', key: 'k', name: 'CI key' };
    const app: BrowserAuditObject = { type: 'Client', key: 'https://app.example/client.json', name: 'Editor' };
    const owner = { role: 'Owner' as const, object: person('Grace') };
    expect(read(event('oauth.connection.revoked', { subject: connection, detail: { cause: 'requested' }, references: [owner] }))).toBe(
      'Revoked API key CI key of Grace',
    );
    expect(
      read(
        event('oauth.connection.revoked', {
          subject: connection,
          detail: { cause: 'member_removed' },
          references: [owner, { role: 'Client', object: app }],
        }),
      ),
    ).toBe('Disconnected Editor of Grace | Member removed');
    expect(
      read(
        event('oauth.connection.replay_revoked', {
          subject: connection,
          detail: { cause: 'replay' },
          references: [owner, { role: 'Client', object: app }],
        }),
      ),
    ).toBe('Disconnected Editor of Grace | A token was used twice');
  });

  it('names the repository of an indexing entry, whose subject is the index', () => {
    const build = { subject: { type: 'Build' as const, key: 'b' }, references: [{ role: 'Repository' as const, object: repository }] };
    expect(read(event('indexing.attempt.claimed', build))).toBe('Started indexing acme/billing');
    expect(read(event('serving.build.published', build))).toBe('Made the index of acme/billing searchable');
    expect(read(event('indexing.attempt.failed', build))).toBe('Indexing of acme/billing failed');
  });

  it('reads an action without a sentence as its label, followed by a named target', () => {
    expect(read(event('later.thing_happened', { subject: group }))).toBe('Later thing happened: Payments');
    expect(read(event('later.thing_happened', { subject: { type: 'Session', key: 's' } }))).toBe('Later thing happened');
  });
});
