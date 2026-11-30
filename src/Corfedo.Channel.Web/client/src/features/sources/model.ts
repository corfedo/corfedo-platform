import type {
  BrowserDiscoveryEntryOutcome,
  BrowserDiscoveryRule,
  BrowserForgeConnection,
  BrowserForgeErrorCategory,
  BrowserSyncKind,
  BrowserSyncRun,
} from '../../api/generated';
import { formatDate, formatDateTime } from '../../lib/time';

/** What a failure category means for the administrator, with the recovery when there is one. */
export const categoryText: Record<BrowserForgeErrorCategory, string> = {
  CredentialRejected: 'The forge rejected the credential. Check that it is correct and has not been revoked.',
  CredentialExpired: 'The credential has expired. Replace it with a new one.',
  InsufficientAccess: 'The credential lacks a permission or scope this connection needs.',
  NotFound: 'The forge did not find the owner, installation or repository.',
  RateLimited: 'The forge rate limit is exhausted. Try again later.',
  Unreachable: 'The forge could not be reached.',
  InvalidResponse: 'The forge returned a response Corfedo could not read.',
};
export const categoryLabel: Record<BrowserForgeErrorCategory, string> = {
  CredentialRejected: 'Credential rejected',
  CredentialExpired: 'Credential expired',
  InsufficientAccess: 'Insufficient access',
  NotFound: 'Not found',
  RateLimited: 'Rate limited',
  Unreachable: 'Unreachable',
  InvalidResponse: 'Invalid response',
};
/** Categories that do not change the connection's state until they persist. */
export const transient = (category?: BrowserForgeErrorCategory | null) => category === 'RateLimited' || category === 'Unreachable';

export const outcomeLabel: Record<BrowserDiscoveryEntryOutcome, string> = {
  Added: 'Added',
  AlreadyPresent: 'Already present',
  NotFound: 'Not found',
  NoAccess: 'No access',
  Excluded: 'Excluded',
  InvalidResponse: 'Check failed',
};

const day = 86_400_000;
/** The expiry warning window of the connection health check. */
export const expiryWarningDays = 14;
export function expiresSoon(connection: BrowserForgeConnection, now = Date.now()) {
  return !!connection.credentialExpiresAt && new Date(connection.credentialExpiresAt).getTime() <= now + expiryWarningDays * day;
}

/** Why a connection needs attention, as one sentence; undefined when it does not. */
export function attention(connection: BrowserForgeConnection, now = Date.now()) {
  if (connection.health !== 'NeedsAttention') return undefined;
  if (connection.lastErrorCategory && !transient(connection.lastErrorCategory)) return categoryText[connection.lastErrorCategory];
  if (connection.credentialExpiresAt) {
    const expires = new Date(connection.credentialExpiresAt);
    return expires.getTime() <= now
      ? 'The credential has expired. Replace it with a new one.'
      : `The credential expires on ${date(connection.credentialExpiresAt)}. Replace it before then.`;
  }
  return 'The last check of this connection failed.';
}

export function selection(rule: BrowserDiscoveryRule) {
  if (rule.listedRepositories != null) {
    const count = Number(rule.listedRepositories);
    return `List of ${count.toLocaleString('en-US')} ${count === 1 ? 'repository' : 'repositories'}`;
  }
  const base = rule.owner ? `Owner ${rule.owner}` : 'All accessible repositories';
  const patterns = rule.include.length + rule.exclude.length;
  return patterns ? `${base} · ${patterns} ${patterns === 1 ? 'pattern' : 'patterns'}` : base;
}

export const date = (value?: string | null) => (value ? formatDate(value) : undefined);
export const dateTime = (value?: string | null) => (value ? formatDateTime(value) : undefined);
export function duration(run: BrowserSyncRun) {
  if (!run.completedAt) return undefined;
  const seconds = Math.max(0, Math.round((new Date(run.completedAt).getTime() - new Date(run.startedAt).getTime()) / 1000));
  return seconds < 60
    ? `${seconds} s`
    : seconds < 3600
      ? `${Math.floor(seconds / 60)} min ${seconds % 60} s`
      : `${Math.floor(seconds / 3600)} h ${Math.floor((seconds % 3600) / 60)} min`;
}
export const count = (value: number | string) => Number(value).toLocaleString('en-US');
/** A time of day, such as "2:20 PM". */
export const time = (value: string) => new Date(value).toLocaleTimeString('en-US', { timeStyle: 'short' });

/**
 * A run's state for display. An active run that recorded a failure or a rate-limit wait continues by itself; a cancelled run with a
 * failure category stopped on that failure, without one because its rule or connection changed.
 */
export function runState(run: BrowserSyncRun): 'completed' | 'limit' | 'failed' | 'cancelled' | 'waiting' | 'active' {
  switch (run.status) {
    case 'Completed':
      return 'completed';
    case 'LimitReached':
      return 'limit';
    case 'Cancelled':
      return run.failureCategory ? 'failed' : 'cancelled';
    default:
      return run.waitingUntil || run.failureCategory ? 'waiting' : 'active';
  }
}

export const kindLabel: Record<BrowserSyncKind, string> = { Discovery: 'Discovery', ChangeCheck: 'Change check' };

/**
 * Inline progress of an active run, such as "214 seen · 12 added" or "120 of 340 checked". A change check counts its repositories with
 * its first batch; until then it is starting.
 */
export function progress(run: BrowserSyncRun) {
  const counts =
    run.kind === 'Discovery'
      ? `${count(run.repositoriesSeen)} seen · ${count(run.repositoriesAdded)} added`
      : Number(run.repositoriesToCheck) === 0
        ? 'Starting'
        : `${count(run.repositoriesChecked)} of ${count(run.repositoriesToCheck)} checked`;
  return run.waitingUntil ? `${counts} · Waiting for rate limit until ${time(run.waitingUntil)}` : counts;
}

/** Scheduled intervals in minutes, as the sync settings offer them. */
export const changeCheckIntervals = [15, 60, 360, 1440];
export const discoveryIntervals = [60, 360, 1440];
export function intervalLabel(minutes?: number | string | null) {
  if (minutes == null) return 'Manual only';
  const value = Number(minutes);
  return value === 15
    ? 'Every 15 minutes'
    : value === 60
      ? 'Every hour'
      : value === 1440
        ? 'Every day'
        : value % 60 === 0
          ? `Every ${value / 60} hours`
          : `Every ${value} minutes`;
}

/** When something next happens, in words: "soon", "in 11 min", "in 4 hr". */
export function until(iso: string, now = Date.now()) {
  const minutes = Math.round((Date.parse(iso) - now) / 60_000);
  if (minutes < 1) return 'soon';
  const relative = new Intl.RelativeTimeFormat('en-US', { numeric: 'auto', style: 'short' });
  return minutes < 60
    ? relative.format(minutes, 'minute')
    : minutes < 60 * 24
      ? relative.format(Math.round(minutes / 60), 'hour')
      : relative.format(Math.round(minutes / 60 / 24), 'day');
}

/**
 * One schedule's line on the overview: what last ran, then when it runs next or Manual only, such as "Checked for changes 4 min ago ·
 * next in 11 min". A schedule without a next time has never run and is due now.
 */
export function scheduleLine(done: string, next: string | null | undefined, minutes: number | string | null | undefined, now = Date.now()) {
  return minutes == null ? `${done} · Manual only` : `${done} · next ${next ? until(next, now) : 'soon'}`;
}

export const maximumListedRepositories = 1000;
/** The include or exclude patterns a rule holds at most, each. */
export const maximumPatterns = 20;
/**
 * The non-blank lines of a pasted list, trimmed. The form writes them back before saving, so the line numbers the server
 * reports for invalid lines are the lines the administrator sees.
 */
export function listLines(text: string) {
  return text
    .split(/\r?\n/)
    .map((line) => line.trim())
    .filter((line) => line.length > 0);
}
