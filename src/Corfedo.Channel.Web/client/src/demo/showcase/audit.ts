import type {
  BrowserAuditCategory,
  BrowserAuditEvent,
  BrowserAuditEventsData,
  BrowserAuditEventsResponses,
  BrowserAuditObject,
  BrowserRecentAuditChangesData,
  BrowserRecentAuditChangesResponses,
} from '../../api/generated';
import { get, paged, type ExampleRoute } from '../example/client';
import { exampleProfileIds } from './aiSettings';
import { ago, company, days, exampleId, hours } from './example';
import { aiko, daniel, ethan, hannah, jonas, lukas, maya, oliver, priya, sofia, tomasz, type Person } from './people';
import { axum, hyper, tokio, type ExampleRepository } from './repositories';
import { serviceAccounts } from './serviceAccounts';

type Entry = BrowserAuditEvent & { category: BrowserAuditCategory; change: boolean };

const workspace: BrowserAuditObject = { type: 'Tenant', key: exampleId('a0c0a0a0', 1), name: company.name };
const actor = (person: { actorId: string; name: string }): BrowserAuditObject => ({
  type: 'Actor',
  key: person.actorId,
  name: person.name,
});
const group = (n: number, name: string): BrowserAuditObject => ({ type: 'Group', key: exampleId('a0c0ab00', n), name });
const [indexer] = serviceAccounts;
// The integration apps of integrations.ts: the partner workspace's Slack app and Acme Robotics' Teams app.
const partnerApp: BrowserAuditObject = { type: 'IntegrationApp', key: exampleId('a0c0e200', 2), name: 'Corfedo for partners' };
const okta: BrowserAuditObject = { type: 'SignInConnection', key: exampleId('a0c0a500', 1), name: 'Okta' };
const github: BrowserAuditObject = { type: 'ForgeConnection', key: exampleId('a0c0c100', 1), name: 'GitHub · acme' };
const cursorApp: BrowserAuditObject = { type: 'Client', key: 'https://clients.cursor.example/app.json', name: 'Cursor' };
const repository = (repo: ExampleRepository): BrowserAuditObject => ({ type: 'Repository', key: repo.repositoryId, name: repo.name });
const roboticsApp: BrowserAuditObject = { type: 'IntegrationApp', key: exampleId('a0c0e200', 4), name: 'Corfedo Robotics' };

/**
 * Two weeks of the example workspace's log. It records no network addresses, as its privacy settings say. The CI indexer's leaked key is
 * revoked and replaced, a member's spending limit is raised, Cursor is left out of the allowed clients, one finding is dismissed and two
 * integration apps are set up. Three repositories are indexed after a change check, each in four automatic steps.
 */
function exampleEvents(): Entry[] {
  let n = 0;
  const entry = (
    minutes: number,
    action: string,
    category: BrowserAuditCategory,
    person: Pick<Person, 'actorId' | 'name'> | null,
    subject: BrowserAuditObject,
    fields: Partial<BrowserAuditEvent> & { change?: boolean } = {},
  ): Entry => ({
    auditEventId: exampleId('a0c0ad00', ++n),
    createdAt: ago(minutes),
    action,
    category,
    change: false,
    actorId: person?.actorId ?? '00000000-0000-0000-0000-000000000000',
    actorName: person?.name,
    actorIsSystem: person === null,
    source: person ? 'Invocation' : 'Worker',
    sourceName: person ? '' : 'discovery',
    channel: person ? 'Browser' : undefined,
    subject,
    references: [],
    userAgent: person
      ? 'Mozilla/5.0 (Macintosh; Intel Mac OS X 15_6) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/19.0 Safari/605.1.15'
      : undefined,
    ...fields,
  });
  const signIn = (minutes: number, person: Person) =>
    entry(
      minutes,
      'session.created',
      'SignIn',
      person,
      { type: 'Session', key: exampleId('a0c0ae00', n + 1) },
      { source: 'SignIn', sourceName: '', channel: undefined, references: [{ role: 'Connection', object: okta }] },
    );
  // One build of a repository: requested by the change check, run by an indexer and made searchable.
  const indexing = (minutes: number, repo: ExampleRepository, build: number): Entry[] => {
    const subject: BrowserAuditObject = { type: 'Build', key: exampleId('a0c0b100', build) };
    const references = [
      { role: 'Repository' as const, object: repository(repo) },
      { role: 'Requester' as const, object: github },
    ];
    const node = { role: 'Node' as const, object: { type: 'Node' as const, key: 'indexer-2' } };
    const commit = `${(build * 7919).toString(16).padStart(4, '0')}c0de`;
    return [
      entry(minutes - 6, 'serving.build.published', 'Processing', null, subject, {
        sourceName: 'fleet-reconciliation',
        references,
        detail: { commit },
      }),
      entry(minutes - 5, 'indexing.completion.received', 'Processing', null, subject, {
        source: 'Engine',
        sourceName: '',
        references: [...references, node],
        detail: { attempt: 1, commit },
      }),
      entry(minutes - 1, 'indexing.attempt.claimed', 'Processing', null, subject, {
        source: 'Engine',
        sourceName: '',
        references: [...references, node],
        detail: { attempt: 1, commit },
      }),
      entry(minutes, 'indexing.build.requested', 'Processing', null, subject, { sourceName: 'forge-sync', references }),
    ];
  };
  const events = [
    signIn(14, priya),
    entry(2 * hours, 'ai.limits.changed', 'Ai', maya, workspace, {
      change: true,
      detail: { actorOverride: { from: 300, to: 900 } },
      references: [{ role: 'Member', object: actor(priya) }],
    }),
    entry(3 * hours + 10, 'integration.app.created', 'Integrations', jonas, partnerApp, { change: true }),
    ...indexing(50, tokio, 31),
    ...indexing(47, axum, 32),
    ...indexing(44, hyper, 33),
    entry(
      1 * hours + 20,
      'oauth.connection.authorized',
      'Identity',
      aiko,
      { type: 'ClientConnection', key: exampleId('a0c0cc00', 5), name: 'Cursor' },
      {
        source: 'OAuth',
        sourceName: '',
        channel: undefined,
        references: [{ role: 'Client', object: cursorApp }],
        detail: {
          resource: 'https://acme.corfedo.example/mcp',
          scopes: ['search', 'offline_access'],
          repositories: 'all',
          existingConsent: false,
        },
      },
    ),
    entry(4 * hours + 5, 'grant.repository.added', 'Access', tomasz, repository(axum), {
      change: true,
      detail: { role: 'maintainer' },
      references: [{ role: 'Holder', object: group(7, 'Payments') }],
    }),
    entry(4 * hours + 30, 'forge.sync.requested', 'Sources', indexer!, github, {
      channel: 'Api',
      clientName: 'Corfedo CLI',
      clientVersion: '0.4.1',
      userAgent: undefined,
    }),
    entry(5 * hours, 'forge.sync.requested', 'Sources', daniel, github),
    entry(
      5 * hours + 40,
      'discovery.page.accepted',
      'Sources',
      null,
      { type: 'DiscoveryRun', key: exampleId('a0c0c300', 8) },
      { sourceName: 'forge-sync', detail: { page: 1 } },
    ),
    entry(
      5 * hours + 41,
      'discovery.run.started',
      'Sources',
      null,
      { type: 'DiscoveryRun', key: exampleId('a0c0c300', 8) },
      { sourceName: 'forge-sync' },
    ),
    ...indexing(7 * hours, tokio, 28),
    ...indexing(7 * hours + 2, hyper, 29),
    entry(
      20 * hours,
      'oauth.connection.replay_revoked',
      'Identity',
      null,
      { type: 'ClientConnection', key: exampleId('a0c0cc00', 4), name: 'Cursor' },
      {
        source: 'OAuth',
        sourceName: '',
        detail: { cause: 'replay' },
        references: [
          { role: 'Owner', object: actor(lukas) },
          { role: 'Client', object: cursorApp },
        ],
      },
    ),
    signIn(1 * days + 2 * hours, hannah),
    entry(
      1 * days + 2 * hours - 9,
      'security.finding.dismissed',
      'Security',
      hannah,
      { type: 'Finding', key: '4812' },
      { detail: { reason: 'not_used' }, references: [{ role: 'Repository', object: repository(axum) }] },
    ),
    entry(2 * days + 30, 'integration.app.ready', 'Integrations', maya, roboticsApp, { change: true }),
    entry(2 * days + 50, 'integration.app.created', 'Integrations', maya, roboticsApp, { change: true }),
    entry(2 * days + 5 * hours, 'group.member.added', 'Access', tomasz, group(7, 'Payments'), {
      change: true,
      references: [{ role: 'Member', object: actor(ethan) }],
    }),
    entry(
      3 * days + 1 * hours,
      'ai.profile.version.published',
      'Ai',
      priya,
      { type: 'AiProfile', key: exampleId('a0c0a200', 2), name: 'Deep review' },
      { change: true, detail: { version: 4 } },
    ),
    entry(4 * days + 6 * hours, 'oauth.client_policy.changed', 'Identity', maya, workspace, { change: true }),
    entry(
      5 * days + 2 * hours,
      'integration.changed',
      'Integrations',
      maya,
      { type: 'IntegrationInstallation', key: exampleId('a0c0e100', 2), name: company.name },
      { change: true, detail: { fields: ['channels'] } },
    ),
    entry(
      6 * days + 3 * hours,
      'oauth.connection.revoked',
      'Identity',
      daniel,
      { type: 'ClientConnection', key: exampleId('a0c0cc00', 2), name: 'CI indexer' },
      { detail: { cause: 'requested' }, references: [{ role: 'Owner', object: actor(indexer!) }] },
    ),
    entry(
      6 * days + 3 * hours - 6,
      'oauth.api_key.created',
      'Identity',
      daniel,
      { type: 'ClientConnection', key: exampleId('a0c0cc00', 1), name: 'CI indexer (replacement)' },
      { change: true, references: [{ role: 'Owner', object: actor(indexer!) }] },
    ),
    entry(7 * days + 2 * hours, 'group.changed', 'Access', priya, group(20, 'Application security'), {
      change: true,
      detail: { descriptionChanged: false, tenantRolesAdded: ['SecurityManager'], tenantRolesRemoved: [] },
    }),
    entry(8 * days + 4 * hours, 'membership.changed', 'Access', maya, actor(oliver), {
      change: true,
      detail: { role: { from: 'member', to: 'administrator' } },
    }),
    entry(
      9 * days + 1 * hours,
      'integration.changed',
      'Integrations',
      jonas,
      { type: 'IntegrationInstallation', key: exampleId('a0c0e100', 1), name: `${company.name} Engineering` },
      { change: true, detail: { fields: ['channels'] } },
    ),
    entry(10 * days + 3 * hours, 'ai.client_agent.changed', 'Ai', maya, workspace, {
      change: true,
      detail: { channel: 'api', enabled: true },
      references: [{ role: 'Profile', object: { type: 'AiProfile', key: exampleProfileIds.fast, name: 'Fast' } }],
    }),
    entry(
      11 * days + 5 * hours,
      'discovery.rule.changed',
      'Sources',
      sofia,
      { type: 'DiscoveryRule', key: exampleId('a0c0c200', 2), name: 'Mobile apps' },
      { change: true },
    ),
    entry(13 * days + 2 * hours, 'tenant.settings.network_addresses.changed', 'Access', maya, workspace, {
      change: true,
      detail: { from: 'shown', to: 'hidden' },
    }),
  ];
  return events.sort((a, b) => b.createdAt.localeCompare(a.createdAt));
}

const visible = ({ category: _category, change: _change, ...event }: Entry): BrowserAuditEvent => event;

export const auditRoutes = (): ExampleRoute[] => [
  get<BrowserAuditEventsData, BrowserAuditEventsResponses>('/web-api/audit', ({ query }) => {
    const [person, from, to, category] = [query.text('actor'), query.text('from'), query.text('to'), query.all('category')];
    const page = paged(
      exampleEvents().filter(
        (event) =>
          (!person || event.actorId === person) &&
          (category.length === 0 || category.includes(event.category)) &&
          (!from || event.createdAt >= from) &&
          (!to || event.createdAt < to),
      ),
      query,
    );
    return { events: page.rows.map(visible), nextCursor: page.nextCursor };
  }),
  get<BrowserRecentAuditChangesData, BrowserRecentAuditChangesResponses>('/web-api/audit/recent-changes', ({ query }) => ({
    events: exampleEvents()
      .filter((event) => event.change)
      .slice(0, query.number('limit') ?? 5)
      .map(visible),
  })),
];
