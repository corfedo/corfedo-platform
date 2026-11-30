import { describe, expect, it } from 'vitest';
import type { BrowserAuditEvent } from '../../api/generated';
import { formatDateTime } from '../../lib/time';
import { actionLabel, browserName, changeRows, dayLabel, detailRows, objectName, performer, sourceLabel, target, through } from './model';
import { auditQuery, auditSearch } from './url';

const event = (patch: Partial<BrowserAuditEvent>): BrowserAuditEvent => ({
  auditEventId: '01a0f759-9b80-7575-9b53-2c0ab723ba5f',
  createdAt: '2026-10-24T10:00:00Z',
  action: 'group.created',
  actorId: '00000000-0000-0000-0000-000000000001',
  actorName: 'Ada',
  actorIsSystem: false,
  source: 'Invocation',
  sourceName: '',
  channel: 'Browser',
  subject: { type: 'Group', key: 'g', name: 'Reviewers' },
  references: [],
  ...patch,
});

describe('audit log entries', () => {
  it('labels registered actions and reads unknown ones as words', () => {
    expect(actionLabel('group.member.added')).toBe('Added to group');
    expect(actionLabel('later.thing_happened')).toBe('Later thing happened');
    expect(actionLabel('integration.installed')).toBe('Integration added');
    expect(actionLabel('integration.suspended')).toBe('Integration suspended');
  });

  it('names agents, Corfedo and people as the performer', () => {
    expect(performer(event({}))).toEqual({ name: 'Ada', detail: undefined });
    expect(performer(event({ runId: '01a0f759-9b80-7575-9b53-2c0ab723ba5e', channel: 'Ai' }))).toEqual({
      name: 'Agent',
      detail: 'for Ada',
    });
    expect(performer(event({ actorIsSystem: true, actorName: null }))).toEqual({ name: 'Corfedo', detail: undefined });
  });

  it('shows an index as its repository and a node by its ID', () => {
    const build = event({
      action: 'indexing.attempt.claimed',
      subject: { type: 'Build', key: 'b' },
      references: [
        { role: 'Repository', object: { type: 'Repository', key: '42', name: 'corfedo/search' } },
        { role: 'Node', object: { type: 'Node', key: 'indexer-1' } },
      ],
    });
    expect(target(build)).toEqual({ name: 'corfedo/search', type: 'Index' });
    expect(target(event({ subject: { type: 'Build', key: 'b' } }))).toEqual({ name: 'Index', type: undefined });
    expect(target(event({}))).toEqual({ name: 'Reviewers', type: 'Group' });
    expect(objectName(build.references[1].object)).toBe('indexer-1');
  });

  it('says how a change entered', () => {
    expect(sourceLabel(event({ channel: 'Mcp' }))).toBe('MCP');
    expect(sourceLabel(event({ source: 'Worker', channel: null, sourceName: 'indexing' }))).toBe('Automatic');
  });

  it('reads detail records as rows', () => {
    expect(detailRows({ from: 'hidden', to: 'shown' })).toEqual([{ label: 'Change', value: 'hidden → shown' }]);
    expect(detailRows({ role: { from: 'member', to: 'administrator' }, tenantRolesAdded: ['audit_reader'], groups: 2 })).toEqual([
      { label: 'Role', value: 'member → administrator' },
      { label: 'Tenant roles added', value: 'audit reader' },
      { label: 'Groups', value: '2' },
    ]);
    expect(detailRows(undefined)).toEqual([]);
  });

  it('names a group membership source as the group page does', () => {
    expect(detailRows({ source: { from: 'manual', to: 'sign_in_claims' }, membersCleared: 3 })).toEqual([
      { label: 'Source', value: 'Manual → Sign-in' },
      { label: 'Members cleared', value: '3' },
    ]);
  });

  it('shows granted scopes exactly and times in local time', () => {
    expect(
      detailRows({
        scopes: ['search', 'offline_access'],
        repositories: 'selected',
        selectedRepositories: 12,
        expiresAt: '2026-11-24T10:00:00Z',
      }),
    ).toEqual([
      { label: 'Scopes', value: 'search, offline_access' },
      { label: 'Repositories', value: 'selected' },
      { label: 'Selected repositories', value: '12' },
      { label: 'Expires at', value: formatDateTime('2026-11-24T10:00:00Z') },
    ]);
  });
});

describe('audit log details', () => {
  it('names changed fields as the settings pages do and leaves out what did not change', () => {
    expect(
      changeRows(event({ detail: { descriptionChanged: false, tenantRolesAdded: ['SecurityManager'], tenantRolesRemoved: [] } })),
    ).toEqual([{ label: 'Workspace roles added', value: 'Security manager' }]);
    expect(changeRows(event({ detail: { actorOverride: { from: 300, to: 900 } } }))).toEqual([
      { label: 'Member’s monthly limit', value: '$300 → $900' },
    ]);
    expect(changeRows(event({ detail: { reason: 'not_used' } }))).toEqual([{ label: 'Reason', value: 'Not used' }]);
    expect(changeRows(event({ detail: { from: 'shown', to: 'hidden' } }))).toEqual([{ label: 'Change', value: 'Shown → Hidden' }]);
    expect(changeRows(event({}))).toEqual([]);
  });

  it('keeps protocol values exact and times local', () => {
    expect(
      changeRows(event({ detail: { scopes: ['search', 'offline_access'], repositories: 'selected', expiresAt: '2026-11-24T10:00:00Z' } })),
    ).toEqual([
      { label: 'Scopes', value: 'search, offline_access' },
      { label: 'Repositories', value: 'Selected' },
      { label: 'Expires at', value: formatDateTime('2026-11-24T10:00:00Z') },
    ]);
  });

  it('names the app with the way in', () => {
    expect(through(event({ channel: 'Api', clientName: 'Corfedo CLI' }))).toBe('API · Corfedo CLI');
    expect(through(event({}))).toBe('Web');
  });

  it('heads the rows of a day with Today, Yesterday or the date', () => {
    const now = new Date(2026, 10, 27, 9, 0);
    expect(dayLabel(new Date(2026, 10, 27, 0, 5).toISOString(), now)).toBe('Today');
    expect(dayLabel(new Date(2026, 10, 26, 23, 55).toISOString(), now)).toBe('Yesterday');
    expect(dayLabel(new Date(2026, 10, 25, 12, 0).toISOString(), now)).toBe('Wednesday, November 25');
    expect(dayLabel(new Date(2025, 11, 31, 12, 0).toISOString(), now)).toBe('Wednesday, December 31, 2025');
  });

  it('reads a browser by its name, version and system', () => {
    expect(
      browserName('Mozilla/5.0 (Macintosh; Intel Mac OS X 15_6) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/19.0 Safari/605.1.15'),
    ).toBe('Safari 19 on macOS');
    expect(
      browserName(
        'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0.0.0 Safari/537.36 Edg/142.0.0.0',
      ),
    ).toBe('Edge 142 on Windows');
    expect(browserName('Mozilla/5.0 (X11; Linux x86_64; rv:145.0) Gecko/20100101 Firefox/145.0')).toBe('Firefox 145 on Linux');
    expect(browserName('curl/8.7.1')).toBe('curl/8.7.1');
  });
});

describe('audit log reads', () => {
  it('reads the filters of an audit log read', () => {
    expect(actionLabel('audit.viewed')).toBe('Audit log viewed');
    expect(detailRows({ categories: ['sign_in', 'processing'], kind: 'activity', since: '2026-10-01T00:00:00Z' })).toEqual([
      { label: 'Categories', value: 'Sign-in, Indexing' },
      { label: 'Kind', value: 'activity' },
      { label: 'Since', value: formatDateTime('2026-10-01T00:00:00Z') },
    ]);
    expect(detailRows({ categories: [] })).toEqual([{ label: 'Categories', value: 'All' }]);
  });
});

describe('audit log URL state', () => {
  it('keeps known values and sends the categories and whole days', () => {
    const search = auditSearch({
      actor: 'not-an-id',
      category: 'access,bogus,access,ai',
      from: '2026-10-01',
      to: '2026-10-02',
      cursor: '!',
    });
    expect(search).toEqual({ actor: undefined, category: 'access,ai', from: '2026-10-01', to: '2026-10-02', cursor: undefined });
    const query = auditQuery(search);
    expect(query.category).toEqual(['Access', 'Ai']);
    expect(Date.parse(query.to!) - Date.parse(query.from!)).toBe(2 * 24 * 3600 * 1000);
  });

  it('leaves Indexing out without a category in the URL, and lists every category under Everything', () => {
    expect(auditQuery(auditSearch({})).category).toEqual(['Access', 'SignIn', 'Identity', 'Sources', 'Ai', 'Security', 'Integrations']);
    expect(auditQuery(auditSearch({ view: 'all' })).category).toEqual([]);
    expect(auditQuery(auditSearch({ category: 'processing' })).category).toEqual(['Processing']);
  });
});
