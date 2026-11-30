import type { BrowserPersonalApiKeyPolicy } from '../../api/generated';
import { BrowserError } from '../../api/http';
import type { ApiKeyPolicyView } from './ApiKeyForm';

/** Whole days in a .NET TimeSpan string (`[-][d.]hh:mm:ss[.fffffff]`), rounded down; at least one day. */
export function timeSpanDays(value: string) {
  const match = /^(-)?(?:(\d+)\.)?(\d{2}):(\d{2}):(\d{2})(?:\.\d{1,7})?$/.exec(value);
  if (!match || match[1]) throw new Error(`Unexpected lifetime ${value}.`);
  const seconds = Number(match[2] ?? 0) * 86_400 + Number(match[3]) * 3_600 + Number(match[4]) * 60 + Number(match[5]);
  return Math.max(1, Math.floor(seconds / 86_400));
}

export function policyView(policy: BrowserPersonalApiKeyPolicy): ApiKeyPolicyView {
  return {
    enabled: policy.enabled,
    defaultLifetimeDays: timeSpanDays(policy.defaultLifetime),
    maximumLifetimeDays: timeSpanDays(policy.maximumLifetime),
  };
}

/** What a "Create API key" action offers, from the caller's personal key policy. */
export type KeyAction =
  { kind: 'pending' } | { kind: 'failed'; error: unknown } | { kind: 'disabled' } | { kind: 'available'; policy: ApiKeyPolicyView };

export function keyAction(query: { isPending: boolean; error: unknown; data?: BrowserPersonalApiKeyPolicy }): KeyAction {
  if (query.data) return query.data.enabled ? { kind: 'available', policy: policyView(query.data) } : { kind: 'disabled' };
  if (query.error) return { kind: 'failed', error: query.error };
  return { kind: 'pending' };
}

/** Creation failures that change what the action offers: the active-key limit (409) and a policy that turned keys off (403). */
export function creationBlock(error: unknown): 'limit' | 'disabled' | undefined {
  if (!(error instanceof BrowserError)) return undefined;
  if (error.status === 409) return 'limit';
  if (error.status === 403) return 'disabled';
  return undefined;
}
