import { notFound, stringifySearchWith } from '@tanstack/react-router';
/**
 * Search parameters are strings read as written: a hand-written `?q=%22return%22` keeps its quotes, `?q=123` stays the text `123`, and
 * links carry strings without added JSON quoting. Of a repeated key the last value counts.
 */
export const searchSerialization = {
  parseSearch: (search: string): Record<string, string> => Object.fromEntries(new URLSearchParams(search)),
  stringifySearch: stringifySearchWith(JSON.stringify),
};
const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
// The server's slug format (TenantSlugs): a DNS label of 2–40 lowercase letters, digits and single hyphens.
const slug = /^[a-z0-9](?:[a-z0-9-]{0,38}[a-z0-9])$/;
const cursor = /^[A-Za-z0-9_-]{1,512}$/;
/** `/settings/members` URL values of the role, status and kind filters, mapped to the API's values. */
export const memberRoles = { administrator: 'Administrator', member: 'Member' } as const;
export const memberStatuses = {
  active: 'Active',
  suspended: 'Suspended',
  deactivated: 'DirectoryDeactivated',
  not_provisioned: 'NotProvisioned',
  account_disabled: 'AccountDisabled',
} as const;
export const memberKinds = { people: 'User', service_accounts: 'ServiceAccount' } as const;
export type MemberSearch = {
  q?: string;
  role?: keyof typeof memberRoles;
  status?: keyof typeof memberStatuses;
  kind?: keyof typeof memberKinds;
  group?: string;
  cursor?: string;
};
/** `/settings/members`: the text search, the filters and the page cursor. Invalid values are dropped. */
export function memberSearch(search: Record<string, unknown>): MemberSearch {
  const key = <T extends object>(values: T, raw: unknown) =>
    typeof raw === 'string' && Object.hasOwn(values, raw) ? (raw as keyof T & string) : undefined;
  const q = typeof search.q === 'string' ? search.q.trim().slice(0, 100) : '';
  return {
    q: q || undefined,
    role: key(memberRoles, search.role),
    status: key(memberStatuses, search.status),
    kind: key(memberKinds, search.kind),
    group: typeof search.group === 'string' && uuid.test(search.group) ? search.group : undefined,
    cursor: typeof search.cursor === 'string' && cursor.test(search.cursor) ? search.cursor : undefined,
  };
}
export type CursorSearch = { cursor?: string };
/** A list page with only the page cursor in the URL. An invalid value is dropped. */
export function cursorSearch(search: Record<string, unknown>): CursorSearch {
  return { cursor: typeof search.cursor === 'string' && cursor.test(search.cursor) ? search.cursor : undefined };
}
export type GroupSearch = { q?: string; cursor?: string };
/** `/settings/groups`: the name search and the page cursor. Invalid values are dropped. */
export function groupSearch(search: Record<string, unknown>): GroupSearch {
  const q = typeof search.q === 'string' ? search.q.trim().slice(0, 100) : '';
  return { q: q || undefined, cursor: typeof search.cursor === 'string' && cursor.test(search.cursor) ? search.cursor : undefined };
}
/** Route parameters that must be UUIDs; any other value is not found. */
export function uuidParams<K extends string>(...names: K[]) {
  return (params: Record<K, string>) => {
    if (names.some((name) => !uuid.test(params[name]))) throw notFound();
    return params;
  };
}
const decimal = /^[1-9][0-9]{0,18}$/;
/** Route parameters that must be positive decimal IDs; any other value is not found. */
export function decimalParams<K extends string>(...names: K[]) {
  return (params: Record<K, string>) => {
    if (names.some((name) => !decimal.test(params[name]))) throw notFound();
    return params;
  };
}
export function isTenantSlug(value: string) {
  return slug.test(value) && !value.includes('--');
}

/** A search parameter limited to known values; anything else falls back to the default (undefined). */
export function oneOf<T extends string>(values: readonly T[], raw: unknown): T | undefined {
  return values.includes(raw as T) ? (raw as T) : undefined;
}
