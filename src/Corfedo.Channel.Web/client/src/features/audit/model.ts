import type {
  BrowserAuditCategory,
  BrowserAuditEvent,
  BrowserAuditObject,
  BrowserAuditObjectRole,
  BrowserAuditObjectType,
} from '../../api/generated';
import { formatDateTime } from '../../lib/time';
import { categories } from './url';

/*
 * Presentation of audit log entries.
 */

export const categoryLabels: Record<BrowserAuditCategory, string> = {
  Access: 'Members and access',
  SignIn: 'Sign-in',
  Identity: 'Client access',
  Sources: 'Sources',
  Processing: 'Indexing',
  Ai: 'AI',
  Security: 'Security',
  Integrations: 'Integrations',
};

const actionLabels: Record<string, string> = {
  'installation.workspace_created': 'Workspace created',
  'installation.setup_completed': 'Setup completed',
  'recovery.issued': 'Recovery started',
  'membership.recovery_appointed': 'Administrator appointed by recovery',
  'recovery.ended': 'Recovery ended',
  'session.created': 'Signed in',
  'session.revoked': 'Session ended',
  'membership.admitted': 'Member joined',
  'membership.changed': 'Member changed',
  'membership.removed': 'Member removed',
  'group.created': 'Group created',
  'group.changed': 'Group changed',
  'group.deleted': 'Group deleted',
  'group.member.added': 'Added to group',
  'group.member.removed': 'Removed from group',
  'grant.repository.added': 'Repository access granted',
  'grant.repository.removed': 'Repository access removed',
  'tenant.base_repository_role.changed': 'Default repository access changed',
  'tenant.slug.changed': 'Workspace address changed',
  'tenant.settings.search_diagnostics.changed': 'Search diagnostics setting changed',
  'tenant.settings.network_addresses.changed': 'Network address setting changed',
  'audit.viewed': 'Audit log viewed',
  'tenant.sign_in.allowed_changed': 'Sign-in methods changed',
  'sign_in.connection.created': 'Sign-in method added',
  'sign_in.connection.changed': 'Sign-in method changed',
  'sign_in.connection.secret_rotated': 'Sign-in secret replaced',
  'sign_in.connection.tested': 'Sign-in method tested',
  'sign_in.connection.activated': 'Sign-in method turned on',
  'sign_in.connection.disabled': 'Sign-in method turned off',
  'sign_in.connection.removed': 'Sign-in method removed',
  'oauth.service_account.created': 'Service account created',
  'oauth.service_account.changed': 'Service account changed',
  'oauth.client_policy.changed': 'Client access changed',
  'tenant.network_policy.changed': 'Allowed networks changed',
  'oauth.api_key_policy.changed': 'API key policy changed',
  'oauth.member_api_key_policy.changed': 'Member API key policy changed',
  'oauth.api_key.created': 'API key created',
  'oauth.api_key.keys_changed': 'API key public keys replaced',
  'oauth.api_key.networks_changed': 'API key allowed networks changed',
  'oauth.connection.authorized': 'App connected',
  'oauth.connection.revoked': 'App disconnected',
  'oauth.connection.replay_revoked': 'App disconnected after token reuse',
  'forge.connection.created': 'Source connection added',
  'forge.connection.changed': 'Source connection changed',
  'forge.connection.tested': 'Source connection tested',
  'forge.connection.deleted': 'Source connection deleted',
  'forge.sync.changed': 'Synchronization changed',
  'forge.sync.requested': 'Synchronization requested',
  'discovery.rule.created': 'Discovery rule added',
  'discovery.rule.changed': 'Discovery rule changed',
  'discovery.rule.deleted': 'Discovery rule deleted',
  'discovery.run.started': 'Discovery started',
  'discovery.page.accepted': 'Repositories discovered',
  'repository.configuration.changed': 'Repository settings changed',
  'repository.indexing.enabled': 'Repository indexing turned on',
  'repository.indexing.disabled': 'Repository indexing turned off',
  'catalog.repository.deleted': 'Repository deleted',
  'saved_context.created': 'Context created',
  'saved_context.changed': 'Context changed',
  'saved_context.deleted': 'Context deleted',
  'indexing.build.requested': 'Indexing requested',
  'indexing.build.accepted': 'Indexing accepted',
  'indexing.attempt.reserved': 'Indexing scheduled',
  'indexing.attempt.claimed': 'Indexing started',
  'indexing.attempt.expired': 'Indexing timed out',
  'indexing.attempt.failed': 'Indexing failed',
  'indexing.reservation.released': 'Indexing slot released',
  'indexing.completion.received': 'Indexing finished',
  'indexing.completion.rejected': 'Indexing result rejected',
  'indexing.completion.revoked': 'Indexing result withdrawn',
  'serving.build.published': 'Index made searchable',
  'serving.discovery.prepared': 'Repository list prepared',
  'serving.discovery.published': 'Repository list made searchable',
  'security.finding.dismissed': 'Finding dismissed',
  'security.finding.reopened': 'Finding reopened',
  'security.finding.merged': 'Findings merged',
  'security.finding.split': 'Finding split',
  'ai.provider.created': 'AI provider added',
  'ai.provider.changed': 'AI provider changed',
  'ai.provider.disabled': 'AI provider turned off',
  'ai.provider.enabled': 'AI provider turned on',
  'ai.provider.prices.changed': 'Model prices changed',
  'ai.provider.model_limits.changed': 'Model limits changed',
  'ai.provider.deleted': 'AI provider deleted',
  'ai.profile.created': 'AI profile created',
  'ai.profile.version.published': 'AI profile changed',
  'ai.profile.availability.changed': 'AI profile availability changed',
  'ai.profile.deleted': 'AI profile deleted',
  'ai.profile.default.changed': 'Default AI profile changed',
  'ai.limits.changed': 'Spending limits changed',
  'ai.instructions.changed': 'Workspace instructions changed',
  'ai.traces.levels.changed': 'AI traces setting changed',
  'ai.client_agent.changed': 'Corfedo AI for clients changed',
  'ai.run.started': 'Agent run started',
  'ai.run.cancel_requested': 'Agent run cancelled',
  'agent_trace.content_viewed': 'AI trace content viewed',
  'conversation.deleted': 'Conversation deleted',
  'integration.installed': 'Integration added',
  'integration.reinstalled': 'Integration reconnected',
  'integration.reauthorization_required': 'Integration needs reconnecting',
  'integration.changed': 'Integration changed',
  'integration.suspended': 'Integration suspended',
  'integration.resumed': 'Integration resumed',
  'integration.uninstalled': 'Integration removed',
  'integration.app.created': 'Integration app set up',
  'integration.app.credentials_changed': 'Integration app credentials changed',
  'integration.app.ready': 'Integration app ready to add',
  'integration.app.disabled': 'Integration app disabled',
  'integration.app.enabled': 'Integration app enabled',
  'integration.app.removed': 'Integration app removed',
  'integration.account.linked': 'Account linked',
  'integration.account.unlinked': 'Account unlinked',
};

/** The action's label; an action without one reads as its name in words. */
export function actionLabel(action: string) {
  const words = action.replaceAll(/[._]/g, ' ');
  return actionLabels[action] ?? words[0].toUpperCase() + words.slice(1);
}

export const objectTypeLabels: Record<BrowserAuditObjectType, string> = {
  Installation: 'Installation',
  Tenant: 'Workspace',
  Actor: 'Person',
  Group: 'Group',
  Repository: 'Repository',
  SignInConnection: 'Sign-in method',
  ClientConnection: 'App connection',
  Session: 'Session',
  Client: 'App',
  RecoveryCapability: 'Recovery',
  RecoverySession: 'Recovery',
  ForgeConnection: 'Source connection',
  DiscoveryRule: 'Discovery rule',
  DiscoveryRun: 'Discovery',
  Build: 'Index',
  ArtifactStorage: 'Storage',
  DiscoverySnapshot: 'Repository list',
  Node: 'Search node',
  Finding: 'Finding',
  AiProvider: 'AI provider',
  AiProfile: 'AI profile',
  Run: 'Agent run',
  Conversation: 'Conversation',
  IntegrationInstallation: 'Integration',
  IntegrationApp: 'Integration app',
  SavedContext: 'Context',
  ScimDirectory: 'Provisioning',
};

export const roleLabels: Record<BrowserAuditObjectRole, string> = {
  Member: 'Member',
  Holder: 'Granted to',
  Repository: 'Repository',
  Owner: 'Owner',
  Requester: 'Requested by',
  Node: 'Node',
  Connection: 'Connection',
  Profile: 'Profile',
  Client: 'Connected app',
  Directory: 'Provisioning',
};

/** An object by its name; an unnamed person is an unnamed account, a node shows its ID and other unnamed objects show their type. */
export function objectName(object: BrowserAuditObject) {
  return object.name ?? (object.type === 'Actor' ? 'Unnamed account' : object.type === 'Node' ? object.key : objectTypeLabels[object.type]);
}

/** The entry's target with its type below: an index reads as its repository. */
export function target(event: BrowserAuditEvent) {
  const repository =
    event.subject.type === 'Build' ? event.references.find((reference) => reference.role === 'Repository')?.object : undefined;
  if (repository) return { name: objectName(repository), type: objectTypeLabels.Build };
  return { name: objectName(event.subject), type: event.subject.name ? objectTypeLabels[event.subject.type] : undefined };
}

const channelLabels = { Browser: 'Web', Api: 'API', Mcp: 'MCP', Ai: 'Agent', Issuer: 'Sign-in', Integration: 'Integration' } as const;

/** Who made the change: a person or service account, an agent acting for one, or Corfedo itself. */
export function performer(event: BrowserAuditEvent) {
  if (event.actorIsSystem) return { name: 'Corfedo', detail: undefined };
  const name = event.actorName ?? 'Unnamed account';
  return event.runId ? { name: 'Agent', detail: `for ${name}` } : { name, detail: undefined };
}

/** How the change entered: the channel of an operation, or the kind of automatic or command-line source. */
export function sourceLabel(event: BrowserAuditEvent) {
  switch (event.source) {
    case 'Invocation':
      return event.channel ? channelLabels[event.channel] : 'Web';
    case 'SignIn':
      return 'Sign-in';
    case 'OAuth':
      return 'App authorization';
    case 'Operator':
      return 'Command line';
    case 'Worker':
      return 'Automatic';
    case 'Engine':
      return 'Search node';
    case 'Directory':
      return 'Provisioning';
  }
}

export type DetailRow = { label: string; value: string };

const words = (key: string) => {
  const spaced = key
    .replaceAll(/([a-z0-9])([A-Z])/g, '$1 $2')
    .replaceAll('_', ' ')
    .toLowerCase();
  return spaced[0].toUpperCase() + spaced.slice(1);
};
const text = (value: unknown): string => {
  if (value === null || value === undefined) return '—';
  if (Array.isArray(value)) return value.length === 0 ? 'none' : value.map(text).join(', ');
  if (typeof value === 'object') {
    const record = value as Record<string, unknown>;
    if ('from' in record && 'to' in record && Object.keys(record).length === 2) return `${text(record.from)} → ${text(record.to)}`;
    return Object.entries(record)
      .map(([key, item]) => `${words(key)}: ${text(item)}`)
      .join('; ');
  }
  return typeof value === 'string' ? value.replaceAll('_', ' ') : String(value);
};

// Fields recorded as protocol values, shown exactly: scope names, resource, redirect and forge addresses, and networks.
const exactFields = new Set(['scopes', 'resource', 'redirect', 'origin', 'networks']);
// The filters of an audit log read: the range ends are times and categories read as their labels.
const timeFields = new Set(['since', 'until']);
// A group's membership source reads as the group page names it.
const groupSources: Record<string, string> = { manual: 'Manual', sign_in_claims: 'Sign-in' };
const field = (key: string, value: unknown) => {
  if (key === 'source' && value !== null && typeof value === 'object') {
    const change = value as { from?: unknown; to?: unknown };
    return [change.from, change.to].map((item) => groupSources[String(item)] ?? text(item)).join(' → ');
  }
  if ((key.endsWith('At') || timeFields.has(key)) && typeof value === 'string') return formatDateTime(value);
  if (key === 'categories' && Array.isArray(value))
    return value.length === 0 ? 'All' : value.map((item) => categoryLabels[categories[String(item)]] ?? text(item)).join(', ');
  if (exactFields.has(key)) return Array.isArray(value) ? value.join(', ') : String(value);
  return text(value);
};

/**
 * The detail record as label and value rows: changes read `from → to`, lists are joined and enum values read as words. Times (fields ending
 * in `At`) read in local time and protocol values read exactly.
 */
export function detailRows(detail: unknown): DetailRow[] {
  if (detail === null || detail === undefined) return [];
  if (typeof detail !== 'object' || Array.isArray(detail)) return [{ label: 'Detail', value: text(detail) }];
  const record = detail as Record<string, unknown>;
  if ('from' in record && 'to' in record && Object.keys(record).length === 2) return [{ label: 'Change', value: text(record) }];
  return Object.entries(record).map(([key, value]) => ({ label: words(key), value: field(key, value) }));
}

/** A recorded value in words: `not_used` and `SecurityManager` read "Not used" and "Security manager". */
export function valueText(value: unknown): string {
  if (value === null || value === undefined) return 'None';
  if (typeof value === 'boolean') return value ? 'Yes' : 'No';
  if (Array.isArray(value)) return value.length === 0 ? 'None' : value.map(valueText).join(', ');
  if (typeof value === 'object') return text(value);
  const spaced = String(value)
    .replaceAll(/([a-z0-9])([A-Z])/g, '$1 $2')
    .replaceAll('_', ' ')
    .toLowerCase();
  return spaced.length > 0 ? spaced[0].toUpperCase() + spaced.slice(1) : spaced;
}

export type Change = { from?: unknown; to?: unknown };
export const isChange = (value: unknown): value is Change =>
  value !== null && typeof value === 'object' && 'from' in value && 'to' in value && Object.keys(value).length === 2;
/** A change as `before → after`. */
export const changeText = (value: unknown, item: (value: unknown) => string = valueText) =>
  isChange(value) ? `${item(value.from)} → ${item(value.to)}` : undefined;
/** A monthly limit in US dollars; no limit reads "None". */
export const money = (value: unknown) => (value === null || value === undefined ? 'None' : `$${Number(value).toLocaleString('en-US')}`);

// Detail fields named as the settings pages name them; other fields read as their name in words.
const detailLabels: Record<string, string> = {
  actorOverride: 'Member’s monthly limit',
  tenantMonthlyLimit: 'Workspace monthly limit',
  actorMonthlyLimit: 'Monthly limit for each member',
  tenantRolesAdded: 'Workspace roles added',
  tenantRolesRemoved: 'Workspace roles removed',
  fields: 'Changed',
  cause: 'Reason',
  reason: 'Reason',
  enabled: 'Turned on',
  channel: 'Clients',
};
const moneyFields = new Set(['actorOverride', 'tenantMonthlyLimit', 'actorMonthlyLimit']);
const kept = (value: unknown) => value !== null && value !== undefined && value !== false && !(Array.isArray(value) && value.length === 0);

/**
 * What an entry changed, as label and value rows: fields named as the settings pages name them, values in words, limits as amounts and
 * changes as `before → after`. Fields that say nothing changed (false, an empty list) are left out.
 */
export function changeRows(event: BrowserAuditEvent): DetailRow[] {
  const detail = event.detail as unknown;
  if (detail === null || detail === undefined) return [];
  if (typeof detail !== 'object' || Array.isArray(detail)) return detailRows(detail);
  if (isChange(detail)) return [{ label: 'Change', value: changeText(detail)! }];
  return Object.entries(detail as Record<string, unknown>)
    .filter(([, value]) => kept(value))
    .map(([key, value]) => ({
      label: detailLabels[key] ?? words(key),
      value: moneyFields.has(key)
        ? (changeText(value, money) ?? money(value))
        : exactFields.has(key) || timeFields.has(key) || key.endsWith('At') || key === 'categories' || key === 'source'
          ? field(key, value)
          : key === 'channel'
            ? String(value).toUpperCase()
            : (changeText(value) ?? valueText(value)),
    }));
}

/** How the change entered, with the app that made it when the entry names one: "MCP · Cursor". */
export const through = (event: BrowserAuditEvent) => [sourceLabel(event), event.clientName].filter(Boolean).join(' · ');

const start = (date: Date) => new Date(date.getFullYear(), date.getMonth(), date.getDate()).getTime();
/** The day of an entry as the heading of its rows: Today, Yesterday, then the weekday and date. */
export function dayLabel(iso: string, now = new Date()) {
  const value = new Date(iso);
  const days = Math.round((start(now) - start(value)) / 86_400_000);
  if (days === 0) return 'Today';
  if (days === 1) return 'Yesterday';
  return value.toLocaleDateString('en-US', {
    weekday: 'long',
    month: 'long',
    day: 'numeric',
    year: value.getFullYear() === now.getFullYear() ? undefined : 'numeric',
  });
}
/** The time of day of an entry under its day's heading. */
export const timeOfDay = (iso: string) => new Date(iso).toLocaleTimeString('en-US', { hour: 'numeric', minute: '2-digit' });
/** An entry's exact time, to the second. */
export const exactTime = (iso: string) => new Date(iso).toLocaleString('en-US', { dateStyle: 'medium', timeStyle: 'medium' });

/** A browser's user agent as its name, version and system, such as "Safari 19 on macOS"; an unrecognized one reads as recorded. */
export function browserName(userAgent: string) {
  const version = (pattern: RegExp, name: string) => {
    const match = pattern.exec(userAgent);
    return match ? `${name} ${match[1]}` : undefined;
  };
  const browser =
    version(/Edg\/(\d+)/, 'Edge') ??
    version(/Firefox\/(\d+)/, 'Firefox') ??
    version(/Chrome\/(\d+)/, 'Chrome') ??
    version(/Version\/(\d+).*Safari/, 'Safari');
  const system = /Windows/.test(userAgent)
    ? 'Windows'
    : /Android/.test(userAgent)
      ? 'Android'
      : /iPhone|iPad/.test(userAgent)
        ? 'iOS'
        : /Mac OS X/.test(userAgent)
          ? 'macOS'
          : /Linux/.test(userAgent)
            ? 'Linux'
            : undefined;
  return browser && system ? `${browser} on ${system}` : userAgent;
}
