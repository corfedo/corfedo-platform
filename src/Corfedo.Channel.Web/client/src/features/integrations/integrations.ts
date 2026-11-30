import {
  AlertTriangleIcon,
  CheckCircle2Icon,
  CircleDashedIcon,
  CirclePauseIcon,
  CircleSlashIcon,
  CircleStopIcon,
  ClockIcon,
  Loader2Icon,
  MessageSquareIcon,
  XCircleIcon,
  type LucideIcon,
} from 'lucide-react';
import type {
  BrowserIntegrationChannelMode,
  BrowserIntegrationProfile,
  BrowserIntegrationQuestionReason,
  BrowserIntegrationQuestionSource,
  BrowserIntegrationQuestionStatus,
  BrowserIntegrationReplyReason,
  BrowserIntegrationStatus,
  BrowserIntegrationSummary,
  BrowserQuestionHealth,
  BrowserSlackAppCheck,
  BrowserSlackInstallOutcome,
  BrowserTeamsBindingOutcome,
  BrowserTeamsBindingStatus,
} from '../../api/generated';
import type { ProviderApp } from './providers/provider';

/** A status badge's tone: `default` for an expected outcome, the others for one that stands out. */
export type Tone = 'success' | 'warning' | 'danger' | 'info' | 'default';
export type Label = { label: string; tone: Tone; icon?: LucideIcon; spin?: boolean };

export const statusLabels: Record<BrowserIntegrationStatus, Label> = {
  Active: { label: 'Active', tone: 'success', icon: CheckCircle2Icon },
  Suspended: { label: 'Suspended', tone: 'warning', icon: CirclePauseIcon },
  ReauthorizationRequired: { label: 'Needs reconnecting', tone: 'danger', icon: XCircleIcon },
  Uninstalled: { label: 'Removed', tone: 'default', icon: CircleSlashIcon },
};

type Stated = Pick<BrowserIntegrationSummary, 'status' | 'missingScopes' | 'app' | 'health'>;

/**
 * An integration's one state, the first that applies: removed, suspended, its app disabled, needs reconnecting, Slack permissions out of date,
 * not answering (its latest questions all went unanswered), waiting for its first message, active.
 */
export function installationState(summary: Stated): Label {
  if (
    summary.status === 'Uninstalled' ||
    summary.status === 'Suspended' ||
    (!summary.app.disabled && summary.status === 'ReauthorizationRequired')
  )
    return statusLabels[summary.status];
  if (summary.app.disabled) return { label: 'App disabled', tone: 'warning', icon: CircleSlashIcon };
  if (summary.missingScopes.length > 0) return { label: 'Permissions out of date', tone: 'warning', icon: AlertTriangleIcon };
  if (summary.health?.unanswered) return { label: 'Not answering', tone: 'warning', icon: AlertTriangleIcon };
  return summary.health?.awaitingFirstRequest
    ? { label: 'Waiting for first message', tone: 'info', icon: CircleDashedIcon }
    : statusLabels[summary.status];
}

/**
 * What an integration needs an administrator for, as the rest of a sentence that starts with its name; undefined when nothing does. A
 * suspended integration and a disabled app are an administrator's own choices and need nothing.
 */
export function integrationAttention(summary: Stated): string | undefined {
  if (summary.status === 'Uninstalled' || summary.status === 'Suspended' || summary.app.disabled) return undefined;
  return summary.status === 'ReauthorizationRequired'
    ? 'needs reconnecting.'
    : summary.missingScopes.length > 0
      ? 'has permissions out of date.'
      : summary.health?.unanswered
        ? 'did not answer recent questions.'
        : undefined;
}

export const appStatusLabels: Record<ProviderApp['status'], Label> = {
  Draft: { label: 'Setup not finished', tone: 'warning', icon: CircleDashedIcon },
  Ready: { label: 'Ready', tone: 'success', icon: CheckCircle2Icon },
  Disabled: { label: 'Disabled', tone: 'default', icon: CircleSlashIcon },
};

/** A ready app that no integration uses. */
export const readyToAddLabel: Label = { label: 'Ready to add', tone: 'info', icon: CircleDashedIcon };

/** An app's kind: provided by Corfedo, or the workspace's own, as its provider names it ("Your Slack app"). */
export const appKind = (app: Pick<ProviderApp, 'kind'>, ownApp: string) => (app.kind === 'Deployment' ? 'Provided by Corfedo' : ownApp);

export const questionSourceLabels: Record<BrowserIntegrationQuestionSource, string> = {
  DirectMessage: 'Direct message',
  ChannelMention: 'Channel mention',
};

// Only an answered question is a success; incomplete answers and failures stand out, and outcomes an administrator chose or expects are
// neutral.
const questionStatusLabels: Record<Exclude<BrowserIntegrationQuestionStatus, 'NotAnswered'>, Label> = {
  Received: { label: 'Received', tone: 'default', icon: ClockIcon },
  Waiting: { label: 'Waiting', tone: 'default', icon: ClockIcon },
  Answering: { label: 'Answering', tone: 'info', icon: Loader2Icon, spin: true },
  Answered: { label: 'Answered', tone: 'success', icon: CheckCircle2Icon },
  IncompleteAnswer: { label: 'Incomplete answer', tone: 'warning', icon: AlertTriangleIcon },
  Stopped: { label: 'Stopped', tone: 'default', icon: CircleStopIcon },
  ReplySent: { label: 'Reply sent', tone: 'default', icon: MessageSquareIcon },
};

// Not answered is neutral when an administrator chose it and a warning when it needs action; failures are a danger.
const notAnsweredTones: Partial<Record<BrowserIntegrationQuestionReason, 'default' | 'warning'>> = {
  InstallationSuspended: 'default',
  ReauthorizationRequired: 'warning',
  AppDisabled: 'warning',
  InstallationInactive: 'warning',
  CannotPost: 'warning',
  EmptyQuestion: 'warning',
  FinishedWithoutAnswer: 'warning',
  LimitReached: 'warning',
};

/** A question's status badge; a question not answered takes its tone from the reason. */
export function questionStatus(question: Pick<BrowserQuestionHealth, 'status' | 'reason'>): Label {
  if (question.status !== 'NotAnswered') return questionStatusLabels[question.status];
  const tone = (question.reason && notAnsweredTones[question.reason]) || 'danger';
  return { label: 'Not answered', tone, icon: tone === 'warning' ? AlertTriangleIcon : tone === 'danger' ? XCircleIcon : CirclePauseIcon };
}

/** Why a question has its status, as its details say. */
/** Whether a question ended without an answer or with an incomplete one. */
export const unansweredQuestion = (question: Pick<BrowserQuestionHealth, 'status'>) =>
  question.status === 'NotAnswered' || question.status === 'IncompleteAnswer';

export const questionReasonLabels: Record<BrowserIntegrationQuestionReason, string> = {
  Retrying: 'Retrying',
  DeliveredAfterRetries: 'Delivered',
  RunStopped: 'Stopped',
  LimitReached: 'A limit was reached',
  RunFailed: 'The run failed',
  FinishedWithoutAnswer: 'Finished without an answer',
  DeliveryFailed: 'Couldn’t be delivered',
  ProcessingFailed: 'Couldn’t be processed',
  InstallationSuspended: 'Integration suspended',
  ReauthorizationRequired: 'Reconnecting needed',
  AppDisabled: 'App disabled',
  InstallationInactive: 'Integration no longer active',
  CannotPost: 'Can’t post in the conversation',
  EmptyQuestion: 'Empty question',
  NoResultRecorded: 'No result recorded',
  ConversationDeleted: 'Conversation deleted',
};

/** Why a question got only a reply that the requester sees. */
export const replyReasonLabels: Record<BrowserIntegrationReplyReason, string> = {
  LinkPrompt: 'Asked to link their account',
  NoProfile: 'No profile chosen',
  ProfileUnavailable: 'Profile not available',
  SpendingLimit: 'Spending limit reached',
  DirectMessagesOnly: 'Answers only in direct messages',
  ChannelNotSelected: 'Channel not enabled',
  PermissionsMissing: 'Permissions out of date',
};

const attempts = (count: number) => (count === 1 ? '1 failed attempt' : `${count} failed attempts`);

/** A provider's names and refusal codes, as the details of its questions need them. */
export type QuestionProvider = { name: string; refusal: (code: string) => { text: string; code?: string } };

/**
 * A question's details: the reason in words, then the failure it names, its error code last. Undefined when there is nothing to add to the
 * status. A failed delivery names Corfedo's failure or the provider's refusal; a failed run names its failure category, and `aiProvider`
 * marks a category that names the AI provider, whose settings the details then lead to.
 */
export function questionDetail(
  question: BrowserQuestionHealth,
  provider: QuestionProvider,
): { text: string; failure?: string; code?: string; aiProvider?: boolean } | undefined {
  if (question.status === 'ReplySent') return question.replyReason ? { text: replyReasonLabels[question.replyReason] } : undefined;
  if (!question.reason) return undefined;
  const count = Number(question.attempts);
  const failure = (reason: { text: string; code?: string } | undefined) => (reason ? { failure: reason.text, code: reason.code } : {});
  switch (question.reason) {
    case 'Retrying':
      return { text: `Retrying after ${attempts(count)}`, ...failure(failureReason(question.errorCode, provider)) };
    case 'DeliveredAfterRetries':
      return { text: `Delivered after ${attempts(count)}` };
    case 'DeliveryFailed':
      return { text: questionReasonLabels.DeliveryFailed, ...failure(failureReason(question.errorCode, provider)) };
    case 'ProcessingFailed':
      return { text: questionReasonLabels.ProcessingFailed, code: question.errorCode ?? undefined };
    case 'RunFailed':
      return {
        text: questionReasonLabels.RunFailed,
        ...failure(runFailure(question.errorCode)),
        ...(question.errorCode?.startsWith('provider_') ? { aiProvider: true } : {}),
      };
    default:
      return { text: questionReasonLabels[question.reason] };
  }
}

/** Why a delivery failed: Corfedo's own failure codes in words, any other as the provider's refusal. */
export function failureReason(code: string | null | undefined, provider: QuestionProvider): { text: string; code?: string } | undefined {
  if (!code) return undefined;
  switch (code) {
    case 'installation_inactive':
      return { text: 'The integration was suspended or removed, or its app was disabled.' };
    case 'run_unreadable':
      return { text: 'The answer could no longer be read for the person who asked.' };
    case 'unexpected_error':
      return { text: 'Something went wrong in Corfedo.' };
    case 'provider_unavailable':
      return { text: `Corfedo can’t send answers to ${provider.name}.` };
    default:
      return provider.refusal(code);
  }
}

// The failure categories of AI runs an administrator can act on; any other is shown as its code.
const runFailures: Record<string, string> = {
  provider_authentication: 'The AI provider rejected the connection’s credentials.',
  provider_unavailable: 'The AI provider could not be reached.',
  provider_rate_limited: 'The AI provider limited the request rate.',
  provider_rejected: 'The AI provider refused the request.',
  provider_disabled: 'The AI provider connection is disabled.',
  provider_endpoint_blocked: 'The AI provider’s address is blocked.',
  recovery_exhausted: 'The run was interrupted too many times.',
  context_exhausted: 'The conversation no longer fit in the model’s context.',
};

/** Why a run failed, in words where its failure category is known; otherwise the category itself. */
export function runFailure(category: string | null | undefined): { text: string; code?: string } | undefined {
  if (!category) return undefined;
  return runFailures[category] ? { text: runFailures[category] } : { text: 'Reason:', code: category };
}

/** "A", "A and B", "A, B and C". */
export function joinNames(names: readonly string[]) {
  return names.length <= 1 ? names.join('') : `${names.slice(0, -1).join(', ')} and ${names[names.length - 1]}`;
}

/**
 * The warning under the installation's profile, where its choice limits who gets answers.
 * The profile grants no access: a run starts only for a linked person who may use it.
 */
export function profileWarning(profile: BrowserIntegrationProfile | null | undefined): string | undefined {
  if (!profile) return 'No profile is chosen. Until one is, Corfedo can’t answer.';
  if (profile.deleted) return 'This profile was deleted. Choose another. Until then, Corfedo can’t answer.';
  if (!profile.restrictedToGroups) return undefined;
  return profile.groups.length > 0
    ? `Only members of ${joinNames(profile.groups)} get answers.`
    : 'No group can use this profile, so only administrators get answers.';
}

/**
 * What Last message says when nothing arrived in the last 30 days. It also invites a test message to the integration's app in the provider's
 * `chat` while the integration can answer: it is active and its app is enabled.
 */
export function noMessages(summary: Pick<BrowserIntegrationSummary, 'status' | 'app'>, chat: string): string {
  const nothing = 'Nothing in the last 30 days.';
  return summary.status === 'Active' && !summary.app.disabled
    ? `${nothing} Message ${summary.app.name} in ${chat} to check that it answers.`
    : nothing;
}

export const maximumChannels = 200;

/** Where the integration answers, as its setting reads. */
export function channelModeText(mode: BrowserIntegrationChannelMode): string {
  switch (mode) {
    case 'Off':
      return 'Direct messages only';
    case 'Selected':
      return 'Direct messages and these channels';
    case 'All':
      return 'Direct messages and every channel the app is in';
  }
}

/** A provider's lines under the channel choices. */
export type ChannelProvider = { selectedChannels?: string; allChannels: string; addToChannel: string };

/** The channel choices of "Answers in", in their order: each mode with its title and the provider's line under it. */
export function channelOptions(provider: ChannelProvider): { value: BrowserIntegrationChannelMode; title: string; line?: string }[] {
  return [
    { value: 'Off', title: 'No channels' },
    { value: 'Selected', title: 'Only the channels you choose', line: provider.selectedChannels },
    { value: 'All', title: 'Every channel the app is in', line: `${provider.allChannels} ${provider.addToChannel}` },
  ];
}

/** What the channel picker says with nothing to list: no match for a search, or an app that is in no channel yet, with what to do about it. */
export const noChannels = (provider: Pick<ChannelProvider, 'addToChannel'>, q: string) =>
  q ? 'No channel matches.' : `The app sees no channel yet. ${provider.addToChannel}`;

/** The channels whose name contains the search text, ignoring case and a leading #. */
export function matchChannels<T extends { name: string }>(channels: readonly T[], q: string): T[] {
  const text = q.trim().replace(/^#/, '').toLowerCase();
  return text ? channels.filter((channel) => channel.name.toLowerCase().includes(text)) : [...channels];
}

/** A provider's rule for adding an app: whether it can be added now, given whether an integration that is not removed uses it. */
export type AddProvider = { canAdd: (app: Pick<ProviderApp, 'kind'>, inUse: boolean) => boolean };

/** An integration as the add rule needs it: the app it uses. */
type AppUser = { app: { appId: string } };

/**
 * The apps an administrator can add now: ready apps their provider lets them add, the workspace's own first. `integrations` are the
 * workspace's integrations that are not removed, which say which apps are in use.
 */
export function addableApps<T extends ProviderApp>(apps: readonly T[], provider: AddProvider, integrations: readonly AppUser[]): T[] {
  return apps
    .filter(
      (app) =>
        app.status === 'Ready' &&
        provider.canAdd(
          app,
          integrations.some((x) => x.app.appId === app.appId),
        ),
    )
    .sort((a, b) => (a.kind === b.kind ? 0 : a.kind === 'Tenant' ? -1 : 1) || a.name.localeCompare(b.name));
}

/**
 * Where a provider's setup continues: adding an app that can be added, finishing an own app's setup, or setting up an app. A disabled app is
 * enabled on its page, and an app that cannot be added again does not count.
 */
export type SetupStep = { step: 'add' | 'continue'; appId: string } | { step: 'new' };

export function setupStep(apps: readonly ProviderApp[], provider: AddProvider, integrations: readonly AppUser[]): SetupStep {
  const addable = addableApps(apps, provider, integrations)[0];
  if (addable) return { step: 'add', appId: addable.appId };
  const unfinished = apps.find((app) => app.kind === 'Tenant' && app.status === 'Draft');
  return unfinished ? { step: 'continue', appId: unfinished.appId } : { step: 'new' };
}

/**
 * The apps with a row of their own under Not connected yet: own apps that no integration uses and no listed approval request is for. An
 * app's request and the app are one unfinished setup, so the request's row stands for both. `integrations` are the workspace's integrations
 * that are not removed, and `requests` the approval requests the list shows.
 */
export function unconnectedApps<T extends ProviderApp>(
  apps: readonly T[],
  integrations: readonly AppUser[],
  requests: readonly { appId: string }[],
): T[] {
  return apps.filter(
    (app) => app.kind === 'Tenant' && !integrations.some((x) => x.app.appId === app.appId) && !requests.some((x) => x.appId === app.appId),
  );
}

/** The next step of an own app no integration uses, on its row under Not connected yet; it opens the app's page. */
export const appNextStep = (status: ProviderApp['status']) => (status === 'Disabled' ? 'App settings' : 'Continue setup');

/**
 * The next step of an approval request, on its row under Not connected yet; it opens the request. Finish adding also completes an approved
 * request for the workspace's own app on the page it opens.
 */
export const requestNextStep = (status: BrowserTeamsBindingStatus) => (status === 'Granted' ? 'Finish adding' : 'Open request');

/** A result shown on a page: a heading and one sentence. */
export type Message = { title: string; detail: string };

// Slack's refusals of an install that an administrator can act on; any other code is shown as Slack reported it.
const installRefusals: Record<string, string> = {
  invalid_code: 'This request was already completed or took too long. Start again from Integrations.',
  code_already_used: 'This request was already completed or took too long. Start again from Integrations.',
  bad_redirect_uri: 'The app’s redirect URLs in Slack do not match. Update the app in Slack with the current manifest, then try again.',
  invalid_client_id: 'Slack does not know the app’s client ID. Check the app’s credentials, then try again.',
  bad_client_secret: 'Slack rejected the app’s client secret. Enter the current one in the app settings, then try again.',
  invalid_scope: 'Slack refused a permission Corfedo asked for. Try again, and if it fails again, check the app in Slack.',
  unapproved_scope: 'Slack has not approved a permission Corfedo asks for. A Slack workspace admin may need to approve the app.',
  ratelimited: 'Slack limited the request rate. Try again in a few minutes.',
  unreachable: 'Slack could not be reached. Try again in a few minutes.',
};

/** What Slack's refusal of an install means for the administrator, in words where the code is known; otherwise the code itself. */
export function installRefusal(code: string | null | undefined): Message {
  return {
    title: 'Slack refused the request',
    detail:
      code && installRefusals[code]
        ? installRefusals[code]
        : code
          ? `Slack refused the request with ${code}. Try again in a few minutes.`
          : 'Slack did not complete the request. Try again in a few minutes.',
  };
}

/** Why an install did not complete, with what to do next; Slack's error code, when it gave one, explains a Slack refusal. */
export function installFailure(outcome: Exclude<BrowserSlackInstallOutcome, 'Installed'>, slackErrorCode?: string | null): Message {
  switch (outcome) {
    case 'Expired':
      return { title: 'Request expired', detail: 'This request expired or was already used. Start again from Integrations.' };
    case 'OtherSession':
      return {
        title: 'Started somewhere else',
        detail: 'This request was started in another browser or by another administrator. Start again here.',
      };
    case 'AppMismatch':
      return { title: 'Different app', detail: 'Slack returned a different app than the one being added. Start again.' };
    case 'ScopeMissing':
      return {
        title: 'Permissions missing',
        detail: 'Slack did not grant every permission the app needs. A Slack workspace admin may need to approve the app, then try again.',
      };
    case 'EnterpriseInstall':
      return {
        title: 'Slack organizations not supported',
        detail: 'Add the app to each Slack workspace instead of the whole organization.',
      };
    case 'WorkspaceBoundToAnotherTenant':
      return {
        title: 'Slack workspace already connected',
        detail: 'This Slack workspace is connected to another Corfedo workspace with this app.',
      };
    case 'AppUnavailable':
      return { title: 'App not ready', detail: 'Finish the app’s setup, or enable it, then try again.' };
    case 'SlackError':
      return installRefusal(slackErrorCode);
  }
}

/** Slack's install redirect: the pending install (state) with its code, the administrator's cancel, or another refusal with Slack's code. */
export type InstallCallback =
  | { kind: 'complete'; pendingInstallId: string; code: string }
  | { kind: 'cancelled' }
  | { kind: 'refused'; code: string }
  | { kind: 'invalid' };

const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export function installCallback(search: Record<string, unknown>): InstallCallback {
  const text = (key: string) => (typeof search[key] === 'string' ? (search[key] as string) : undefined);
  const error = text('error');
  if (error) return error === 'access_denied' ? { kind: 'cancelled' } : { kind: 'refused', code: error.slice(0, 64) };
  const state = text('state'),
    code = text('code');
  return state && uuid.test(state) && code ? { kind: 'complete', pendingInstallId: state.toLowerCase(), code } : { kind: 'invalid' };
}

/** The current outcome of an app's check: the later of its success and failure. */
export function checkOutcome(
  check: BrowserSlackAppCheck | null | undefined,
): { ok: true; at: string } | { ok: false; at: string; code: string } | undefined {
  if (!check) return undefined;
  const succeeded = check.succeededAt ? Date.parse(check.succeededAt) : -Infinity,
    failed = check.failedAt ? Date.parse(check.failedAt) : -Infinity;
  return failed > succeeded ? { ok: false, at: check.failedAt!, code: check.failureCode ?? '' } : { ok: true, at: check.succeededAt! };
}

const tokenRejected = 'Slack rejected the app-level token. Create a new one with the connections:write scope and enter it.';
const checkFailures: Record<string, string> = {
  invalid_auth: tokenRejected,
  token_revoked: tokenRejected,
  not_authed: tokenRejected,
  account_inactive: tokenRejected,
  not_allowed_token_type: 'This is not an app-level token. Enter the token that starts with xapp-.',
  app_mismatch: 'The token belongs to another Slack app. Enter this app’s app-level token.',
};

/** What a failed check means for the administrator, in words where the code is known; otherwise the code itself. */
export function checkFailure(code: string): { text: string; code?: string } {
  return checkFailures[code] ? { text: checkFailures[code] } : { text: 'Slack refused the connection:', code };
}

/**
 * What removing an integration removes, for its confirmation. `workspace` is the provider's noun for what the integration connects and `name`
 * the integration's, so the sentence does not read as the Corfedo workspace of the same name.
 */
export function removeConsequence(linkedAccounts: number, workspace: string, name: string) {
  const links =
    linkedAccounts === 0
      ? 'No accounts are linked.'
      : linkedAccounts === 1
        ? 'The one linked account is removed.'
        : `The ${linkedAccounts} linked accounts are removed.`;
  return `People in the ${workspace} ${name} stop getting answers, and answers in progress stop. ${links} This cannot be undone. Adding it again starts over.`;
}

// Entra's refusals of a token request that an administrator can act on; any other code is shown as Entra reported it.
const tokenRefusals: Record<string, string> = {
  AADSTS7000215: 'Microsoft rejected the client secret. Enter the secret’s value, not its ID.',
  AADSTS7000222: 'The client secret expired. Add a new one in Microsoft Entra and enter it.',
  AADSTS700016: 'This application ID is not in that directory. Check the application ID and directory ID.',
  AADSTS90002: 'Microsoft does not know this directory ID. Check it on the app’s Overview page.',
  AADSTS700027: 'Microsoft rejected the certificate. Upload this certificate to the app in Microsoft Entra.',
  AADSTS7000229: 'The app has no service principal in that tenant yet.',
};

/** What Entra's refusal of a token request means for the administrator, in words where the code is known; otherwise the code itself. */
export function tokenFailure(code: string): { text: string; code?: string } {
  return tokenRefusals[code] ? { text: tokenRefusals[code] } : { text: 'Microsoft refused the request:', code };
}

/** Why adding to a Microsoft organization did not complete, with what to do next; `retry` where trying again can change the outcome. */
export function bindingFailure(
  outcome: Exclude<BrowserTeamsBindingOutcome, 'Bound'>,
  entraErrorCode?: string | null,
): Message & { retry?: boolean } {
  switch (outcome) {
    case 'Expired':
      return { title: 'Request expired', detail: 'This request expired. Start again from Integrations.' };
    case 'OtherSession':
      return {
        title: 'Started somewhere else',
        detail: 'This request was started in another browser or by another administrator. Start again here.',
      };
    case 'Declined':
      return { title: 'Nothing was added', detail: 'Nothing was added. The approval was declined.' };
    case 'TenantMismatch':
      return {
        title: 'Another Microsoft organization',
        detail:
          'The approval came from another Microsoft organization. Your own Teams app works only in the organization that registered it.',
      };
    case 'ConsentNotFound':
      return {
        title: 'Approval not found',
        retry: true,
        detail: 'Microsoft has no approval for this app in that organization yet. It can take a few minutes. Try again.',
      };
    case 'TenantBoundToAnotherTenant':
      return {
        title: 'Organization already connected',
        detail: 'This Microsoft organization is already connected to another Corfedo workspace.',
      };
    case 'AppUnavailable':
      return { title: 'App not ready', retry: true, detail: 'Finish the app’s setup, or enable it, then try again.' };
    case 'EntraError':
      return {
        title: 'Microsoft refused the request',
        retry: true,
        detail: entraErrorCode ? `Microsoft refused the request with ${entraErrorCode}.` : 'Microsoft refused the request.',
      };
  }
}

/** Entra's admin consent redirect: the pending binding (state) with the consenting tenant, or a declined or refused consent. */
export type ConsentCallback =
  { kind: 'complete'; pendingBindingId: string; adminConsent: boolean; tenant?: string; error?: string } | { kind: 'invalid' };

export function consentCallback(search: Record<string, unknown>): ConsentCallback {
  const text = (key: string) => (typeof search[key] === 'string' ? (search[key] as string) : undefined);
  const state = text('state');
  if (!state || !uuid.test(state)) return { kind: 'invalid' };
  const error = text('error')?.slice(0, 256);
  const tenant = text('tenant');
  const adminConsent = !error && text('admin_consent')?.toLowerCase() === 'true' && !!tenant && uuid.test(tenant);
  return {
    kind: 'complete',
    pendingBindingId: state.toLowerCase(),
    adminConsent,
    tenant: adminConsent ? tenant!.toLowerCase() : undefined,
    error,
  };
}

/** An approval request's status, on its page and in the Integrations list. */
export const bindingStatusLabels: Record<BrowserTeamsBindingStatus, Label> = {
  Waiting: { label: 'Waiting for approval', tone: 'default', icon: ClockIcon },
  Granted: { label: 'Approved', tone: 'info', icon: readyToAddLabel.icon },
  Declined: { label: 'Declined', tone: 'default', icon: CircleSlashIcon },
  Confirmed: { label: 'Added', tone: 'success', icon: CheckCircle2Icon },
  Rejected: { label: 'Rejected', tone: 'default', icon: CircleSlashIcon },
  Cancelled: { label: 'Cancelled', tone: 'default', icon: CircleSlashIcon },
  Expired: { label: 'Expired', tone: 'default', icon: CircleSlashIcon },
};
