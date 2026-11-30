import type { BrowserAuditCategory, BrowserAuditEventsData } from '../../api/generated';

/*
 * Audit log URL state. Invalid values are dropped to their defaults.
 */

const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const day = /^\d{4}-\d{2}-\d{2}$/;
const cursor = /^[A-Za-z0-9_-]{1,320}$/;

/** Categories as written in the URL, comma-separated: `category=access,sign_in`; without one every category is listed. */
export const categories: Record<string, BrowserAuditCategory> = {
  access: 'Access',
  sign_in: 'SignIn',
  identity: 'Identity',
  sources: 'Sources',
  processing: 'Processing',
  ai: 'Ai',
  security: 'Security',
  integrations: 'Integrations',
};

/** The selected categories of the URL state; none for every category. */
export const selectedCategories = (search: AuditSearch) => search.category?.split(',') ?? [];

/** `view=all` lists every category; without it the log leaves out Indexing, the automatic steps of every build. */
export type AuditSearch = { actor?: string; category?: string; from?: string; to?: string; view?: 'all'; cursor?: string };

const date = (value: unknown) => (typeof value === 'string' && day.test(value) && !Number.isNaN(Date.parse(value)) ? value : undefined);

/** `/settings/audit`: the person, the categories, the days and the page cursor. */
export function auditSearch(search: Record<string, unknown>): AuditSearch {
  const known = typeof search.category === 'string' ? [...new Set(search.category.split(',').filter((value) => value in categories))] : [];
  return {
    actor: typeof search.actor === 'string' && uuid.test(search.actor) ? search.actor : undefined,
    category: known.length > 0 ? known.join(',') : undefined,
    from: date(search.from),
    to: date(search.to),
    view: search.view === 'all' ? 'all' : undefined,
    cursor: typeof search.cursor === 'string' && cursor.test(search.cursor) ? search.cursor : undefined,
  };
}

/** The start of a local calendar day as an instant. */
const startOf = (value: string, days = 0) => {
  const [year, month, dayOfMonth] = value.split('-').map(Number);
  return new Date(year, month - 1, dayOfMonth + days).toISOString();
};

/** The categories the request lists: the selected ones, otherwise every category, without Indexing unless the view lists everything. */
const listedCategories = (search: AuditSearch) => {
  const selected = selectedCategories(search);
  if (selected.length > 0) return selected.map((value) => categories[value]);
  return search.view === 'all' ? [] : Object.values(categories).filter((category) => category !== 'Processing');
};

/** The list request for the URL state; `to` includes its whole day. */
export function auditQuery(search: AuditSearch): NonNullable<BrowserAuditEventsData['query']> {
  return {
    actor: search.actor,
    category: listedCategories(search),
    from: search.from && startOf(search.from),
    to: search.to && startOf(search.to, 1),
    cursor: search.cursor,
  };
}
