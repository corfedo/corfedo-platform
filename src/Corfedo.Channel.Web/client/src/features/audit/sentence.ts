import type { BrowserAuditEvent, BrowserAuditObject, BrowserAuditObjectRole } from '../../api/generated';
import { actionLabel, changeText, isChange, money, valueText } from './model';

/*
 * What an audit log entry did, as one sentence after the person's name.
 */

/** A piece of a sentence: words, or an object the entry names. */
export type SentencePart = string | BrowserAuditObject;
/** The sentence of an entry, with the changed value or the reason as its note. */
export type Sentence = { parts: SentencePart[]; note?: string };

type Entry = {
  subject: BrowserAuditObject;
  ref: (role: BrowserAuditObjectRole) => BrowserAuditObject | undefined;
  detail: Record<string, unknown>;
};
type Writer = (entry: Entry) => Sentence;

const present = (parts: (SentencePart | undefined)[]) => parts.filter((part): part is SentencePart => part !== undefined);
const on =
  (before: string, after?: string): Writer =>
  (entry) => ({ parts: present([before, entry.subject, after]) });
const say =
  (text: string): Writer =>
  () => ({ parts: [text] });
/** An indexing entry names its repository; its subject is the index. */
const index =
  (before: string, after?: string): Writer =>
  (entry) => ({ parts: present([before, entry.ref('Repository') ?? entry.subject, after]) });

const writers: Record<string, Writer> = {
  'installation.workspace_created': say('Created the workspace'),
  'installation.setup_completed': on('Completed setup with', 'as the first administrator'),
  'recovery.issued': say('Started recovery'),
  'membership.recovery_appointed': on('Appointed', 'as an administrator by recovery'),
  'recovery.ended': say('Ended recovery'),
  'session.created': (entry) => ({ parts: present(['Signed in', entry.ref('Connection') && 'with', entry.ref('Connection')]) }),
  'session.revoked': (entry) =>
    entry.detail.cause === 'signed_out' || !entry.ref('Owner')
      ? { parts: ['Signed out'] }
      : { parts: ['Ended a session of', entry.ref('Owner')!], note: valueText(entry.detail.cause) },
  'membership.admitted': (entry) => ({
    parts: present(['Joined the workspace', entry.ref('Connection') && 'through', entry.ref('Connection')]),
  }),
  'membership.changed': (entry) => ({
    parts: [entry.detail.role ? 'Changed the role of' : 'Changed the membership of', entry.subject],
    note: changeText(entry.detail.role) ?? changeText(entry.detail.state),
  }),
  'membership.removed': on('Removed', 'from the workspace'),
  'group.created': on('Created group'),
  'group.changed': (entry) => ({
    parts: ['Changed group', entry.subject],
    note:
      changeText(entry.detail.name) ??
      (Array.isArray(entry.detail.tenantRolesAdded) && entry.detail.tenantRolesAdded.length > 0
        ? `Added role ${valueText(entry.detail.tenantRolesAdded)}`
        : undefined),
  }),
  'group.deleted': on('Deleted group'),
  'group.member.added': (entry) => ({ parts: present(['Added', entry.ref('Member'), 'to', entry.subject]) }),
  'group.member.removed': (entry) => ({ parts: present(['Removed', entry.ref('Member'), 'from', entry.subject]) }),
  'grant.repository.added': (entry) => ({
    parts: present(['Gave', entry.ref('Holder'), 'access to', entry.subject]),
    note: entry.detail.role ? valueText(entry.detail.role) : undefined,
  }),
  'grant.repository.removed': (entry) => ({ parts: present(['Removed the access of', entry.ref('Holder'), 'to', entry.subject]) }),
  'tenant.base_repository_role.changed': (entry) => ({ parts: ['Changed the default repository access'], note: changeText(entry.detail) }),
  'tenant.slug.changed': (entry) => ({ parts: ['Changed the workspace address'], note: changeText(entry.detail, String) }),
  'tenant.settings.network_addresses.changed': (entry) => ({
    parts: ['Changed whether network addresses are shown'],
    note: changeText(entry.detail),
  }),
  'tenant.settings.search_diagnostics.changed': (entry) => ({
    parts: ['Changed the search diagnostics setting'],
    note: changeText(entry.detail),
  }),
  'tenant.settings.credential_masking.changed': (entry) => ({ parts: ['Changed credential masking'], note: changeText(entry.detail) }),
  'audit.viewed': say('Viewed the audit log'),
  'tenant.sign_in.allowed_changed': say('Changed the sign-in methods'),
  'sign_in.connection.created': on('Added sign-in method'),
  'sign_in.connection.changed': on('Changed sign-in method'),
  'sign_in.connection.secret_rotated': on('Replaced the secret of sign-in method'),
  'sign_in.connection.tested': on('Tested sign-in method'),
  'sign_in.connection.activated': on('Turned on sign-in method'),
  'sign_in.connection.disabled': on('Turned off sign-in method'),
  'sign_in.connection.removed': on('Removed sign-in method'),
  'scim.directory.created': (entry) => ({
    parts: present(['Set up provisioning', entry.ref('Connection') && 'for', entry.ref('Connection')]),
  }),
  'scim.directory.proven': say('Confirmed provisioning with a test sign-in'),
  'scim.directory.state_changed': (entry) => ({ parts: ['Changed the provisioning state'], note: changeText(entry.detail) }),
  'scim.directory.detached': say('Disconnected provisioning'),
  'scim.credential.created': say('Created a provisioning credential'),
  'scim.credential.revoked': say('Revoked a provisioning credential'),
  'scim.user.provisioned': (entry) => ({
    parts: ['Provisioned', entry.subject],
    note: entry.detail.membership ? valueText(entry.detail.membership) : undefined,
  }),
  'scim.user.changed': (entry) => ({
    parts: ['Changed', entry.subject, 'from the directory'],
    note: Array.isArray(entry.detail.attributes) && entry.detail.attributes.length > 0 ? valueText(entry.detail.attributes) : undefined,
  }),
  'scim.handover.created': on('Offered group', 'to the directory'),
  'scim.handover.deleted': on('Withdrew the offer of group', 'to the directory'),
  'oauth.service_account.created': on('Created service account'),
  'oauth.service_account.changed': (entry) => ({
    parts: ['Changed service account', entry.subject],
    note: changeText(entry.detail.state) ?? changeText(entry.detail.name, String),
  }),
  'oauth.client_policy.changed': say('Changed client access'),
  'tenant.network_policy.changed': say('Changed the allowed networks'),
  'oauth.api_key_policy.changed': say('Changed the API key policy'),
  'oauth.member_api_key_policy.changed': on('Changed the API key policy of'),
  'oauth.api_key.created': (entry) => ({
    parts: present(['Created API key', entry.subject, entry.ref('Owner') && 'for', entry.ref('Owner')]),
  }),
  'oauth.api_key.keys_changed': on('Replaced the public keys of API key'),
  'oauth.api_key.networks_changed': on('Changed the allowed networks of API key'),
  'oauth.connection.authorized': (entry) => ({ parts: ['Connected', entry.ref('Client') ?? entry.subject] }),
  'oauth.connection.revoked': (entry) => {
    const client = entry.ref('Client'),
      owner = entry.ref('Owner');
    return {
      parts: present(client ? ['Disconnected', client, owner && 'of', owner] : ['Revoked API key', entry.subject, owner && 'of', owner]),
      note: entry.detail.cause === 'requested' ? undefined : valueText(entry.detail.cause),
    };
  },
  'oauth.connection.replay_revoked': (entry) => ({
    parts: present(['Disconnected', entry.ref('Client') ?? entry.subject, entry.ref('Owner') && 'of', entry.ref('Owner')]),
    note: 'A token was used twice',
  }),
  'forge.connection.created': on('Added source connection'),
  'forge.connection.changed': on('Changed source connection'),
  'forge.connection.tested': on('Tested source connection'),
  'forge.connection.deleted': on('Deleted source connection'),
  'forge.sync.changed': on('Changed the synchronization schedule of'),
  'forge.sync.requested': on('Requested synchronization of'),
  'discovery.rule.created': on('Added discovery rule'),
  'discovery.rule.changed': on('Changed discovery rule'),
  'discovery.rule.deleted': on('Deleted discovery rule'),
  'discovery.run.started': say('Started discovery'),
  'discovery.page.accepted': (entry) => ({
    parts: ['Discovered repositories'],
    note: entry.detail.page ? `Page ${String(entry.detail.page)}` : undefined,
  }),
  'repository.configuration.changed': on('Changed the settings of'),
  'repository.indexing.enabled': on('Turned on indexing of'),
  'repository.indexing.disabled': on('Turned off indexing of'),
  'catalog.repository.deleted': on('Deleted repository'),
  'saved_context.created': on('Created context'),
  'saved_context.changed': on('Changed context'),
  'saved_context.deleted': on('Deleted context'),
  'indexing.build.requested': index('Requested indexing of'),
  'indexing.build.accepted': index('Accepted the index of'),
  'indexing.attempt.reserved': index('Scheduled indexing of'),
  'indexing.attempt.claimed': index('Started indexing'),
  'indexing.attempt.expired': index('Indexing of', 'timed out'),
  'indexing.attempt.failed': index('Indexing of', 'failed'),
  'indexing.reservation.released': index('Released the indexing slot of'),
  'indexing.completion.received': index('Finished indexing'),
  'indexing.completion.rejected': index('Rejected the indexing result of'),
  'indexing.completion.revoked': index('Withdrew the indexing result of'),
  'serving.build.published': index('Made the index of', 'searchable'),
  'serving.discovery.prepared': say('Prepared the repository list'),
  'serving.discovery.published': say('Made the repository list searchable'),
  'security.finding.dismissed': (entry) => ({
    parts: present(['Dismissed a finding', entry.ref('Repository') && 'in', entry.ref('Repository')]),
    note: valueText(entry.detail.reason),
  }),
  'security.finding.reopened': (entry) => ({
    parts: present(['Reopened a finding', entry.ref('Repository') && 'in', entry.ref('Repository')]),
  }),
  'security.finding.merged': (entry) => ({
    parts: present(['Merged a finding into another', entry.ref('Repository') && 'in', entry.ref('Repository')]),
  }),
  'security.finding.split': (entry) => ({
    parts: present(['Split a finding from another', entry.ref('Repository') && 'in', entry.ref('Repository')]),
  }),
  'ai.provider.created': on('Added AI provider'),
  'ai.provider.changed': on('Changed AI provider'),
  'ai.provider.disabled': on('Turned off AI provider'),
  'ai.provider.enabled': on('Turned on AI provider'),
  'ai.provider.prices.changed': on('Changed the model prices of'),
  'ai.provider.model_limits.changed': on('Changed the model limits of'),
  'ai.provider.deleted': on('Deleted AI provider'),
  'ai.profile.created': on('Created AI profile'),
  'ai.profile.version.published': (entry) => ({
    parts: ['Changed AI profile', entry.subject],
    note: entry.detail.version ? `Version ${String(entry.detail.version)}` : undefined,
  }),
  'ai.profile.availability.changed': on('Changed who can use AI profile'),
  'ai.profile.deleted': on('Deleted AI profile'),
  'ai.profile.default.changed': (entry) => ({
    parts: entry.ref('Profile') ? ['Made', entry.ref('Profile')!, 'the default AI profile'] : ['Removed the default AI profile'],
  }),
  'ai.limits.changed': (entry) => {
    const member = entry.ref('Member'),
      own = entry.detail.actorOverride;
    if (member && isChange(own)) {
      const verb =
        own.to === null || own.to === undefined
          ? 'Removed'
          : own.from === null || own.from === undefined
            ? 'Set'
            : Number(own.to) > Number(own.from)
              ? 'Raised'
              : 'Lowered';
      return { parts: [`${verb} the monthly spending limit of`, member], note: changeText(own, money) };
    }
    return {
      parts: ['Changed the spending limits'],
      note: changeText(entry.detail.tenantMonthlyLimit ?? entry.detail.actorMonthlyLimit, money),
    };
  },
  'ai.instructions.changed': say('Changed the workspace instructions'),
  'ai.traces.levels.changed': say('Changed the AI traces setting'),
  'ai.client_agent.changed': (entry) => ({
    parts: present([
      `${entry.detail.enabled ? 'Turned on' : 'Turned off'} Corfedo AI for ${String(entry.detail.channel).toUpperCase()} clients`,
      entry.ref('Profile') && 'with',
      entry.ref('Profile'),
    ]),
  }),
  'ai.run.started': (entry) => ({ parts: present(['Started an agent run', entry.ref('Profile') && 'with', entry.ref('Profile')]) }),
  'ai.run.cancel_requested': say('Cancelled an agent run'),
  'agent_trace.content_viewed': (entry) => ({
    parts: present(['Viewed the AI trace content', entry.ref('Owner') && 'of', entry.ref('Owner')]),
  }),
  'conversation.deleted': say('Deleted a conversation'),
  'integration.installed': on('Added integration'),
  'integration.reinstalled': on('Reconnected integration'),
  'integration.reauthorization_required': on('Integration', 'needs reconnecting'),
  'integration.changed': (entry) => ({
    parts: ['Changed integration', entry.subject],
    note: Array.isArray(entry.detail.fields) ? valueText(entry.detail.fields) : undefined,
  }),
  'integration.suspended': on('Suspended integration'),
  'integration.resumed': on('Resumed integration'),
  'integration.uninstalled': on('Removed integration'),
  'integration.app.created': on('Set up integration app'),
  'integration.app.credentials_changed': on('Changed the credentials of integration app'),
  'integration.app.ready': on('Integration app', 'is ready to add'),
  'integration.app.disabled': on('Disabled integration app'),
  'integration.app.enabled': on('Enabled integration app'),
  'integration.app.removed': on('Removed integration app'),
  'integration.account.linked': on('Linked an account in'),
  'integration.account.unlinked': on('Unlinked an account in'),
};

/** The entry's sentence; an action without one reads as its label, followed by its named target. */
export function sentence(event: BrowserAuditEvent): Sentence {
  const detail =
    event.detail !== null && typeof event.detail === 'object' && !Array.isArray(event.detail)
      ? (event.detail as Record<string, unknown>)
      : {};
  const entry: Entry = {
    subject: event.subject,
    ref: (role) => event.references.find((reference) => reference.role === role)?.object,
    detail,
  };
  return (
    writers[event.action]?.(entry) ?? {
      parts: event.subject.name ? [`${actionLabel(event.action)}:`, event.subject] : [actionLabel(event.action)],
    }
  );
}
