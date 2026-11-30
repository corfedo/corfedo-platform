import type { BrowserAgentRunsData } from '../../api/generated';
import { oneOf } from '../../routes/search';

/*
 * Runs URL state. Invalid values are dropped to their defaults.
 */

const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const day = /^\d{4}-\d{2}-\d{2}$/;
const cursor = /^[A-Za-z0-9_-]{1,200}$/;
const control = /[\u0000-\u001f\u007f-\u009f]/;
/** The node IDs of a trace: `run`, or a kind and its record ID (an attempt adds its number). */
const node = /^(run|(agent|call|tool|wait):[0-9a-f]{32}|attempt:[0-9a-f]{32}:[1-9][0-9]{0,8})$/;

export const origins = ['browser', 'api', 'mcp', 'ai', 'integration'] as const;
export const outcomes = ['running', 'completed', 'limited', 'failed', 'cancelled'] as const;
/**
 * AI traces (`/traces`) lists the actor's own runs and opens their traces at `/traces/:runId`; AI traces in Settings (`/settings/traces`) every run of the
 * workspace, with traces at `/settings/traces/:runId`. The list is the scope of every request the pages make.
 */
export type RunList = 'mine' | 'all';
export const traceScope = (list: RunList) => (list === 'all' ? ('All' as const) : ('Mine' as const));
export type RunOrigin = (typeof origins)[number];
export type RunOutcome = (typeof outcomes)[number];

const text = (value: unknown) => (typeof value === 'string' ? value : undefined);
const date = (value: unknown) => (typeof value === 'string' && day.test(value) && !Number.isNaN(Date.parse(value)) ? value : undefined);

/** A run list's filters and page cursor: the person on the Settings list, the title search on the own list. */
export type RunsSearch = {
  actor?: string;
  origin?: RunOrigin;
  outcome?: RunOutcome;
  profile?: string;
  from?: string;
  to?: string;
  q?: string;
  cursor?: string;
};
function filters(search: Record<string, unknown>): RunsSearch {
  return {
    origin: oneOf(origins, search.origin),
    outcome: oneOf(outcomes, search.outcome),
    profile: typeof search.profile === 'string' && uuid.test(search.profile) ? search.profile : undefined,
    from: date(search.from),
    to: date(search.to),
    cursor: typeof search.cursor === 'string' && cursor.test(search.cursor) ? search.cursor : undefined,
  };
}

/** `/traces`: the filters, the title search and the page cursor. */
export function runsSearch(search: Record<string, unknown>): RunsSearch {
  const q = text(search.q)?.trim();
  return { ...filters(search), q: q && q.length <= 200 && !control.test(q) ? q : undefined };
}

/** `/settings/traces`: the person, the filters and the page cursor. */
export function agentRunsSearch(search: Record<string, unknown>): RunsSearch {
  return { ...filters(search), actor: typeof search.actor === 'string' && uuid.test(search.actor) ? search.actor : undefined };
}

/** `/traces/:runId` and `/settings/traces/:runId`: the selected row. */
export type TraceSearch = { node?: string };
export function traceSearch(search: Record<string, unknown>): TraceSearch {
  return { node: typeof search.node === 'string' && node.test(search.node) ? search.node : undefined };
}

const capitalized = <T extends string>(value: T) => (value[0].toUpperCase() + value.slice(1)) as Capitalize<T>;
/** The start of a local calendar day as an instant. */
const startOf = (value: string, days = 0) => {
  const [year, month, dayOfMonth] = value.split('-').map(Number);
  return new Date(year, month - 1, dayOfMonth + days).toISOString();
};

/** The list request for a list's URL state; `to` includes its whole day. Person applies to the Settings list and the title search to the own list. */
export function runsQuery(list: RunList, search: RunsSearch): NonNullable<BrowserAgentRunsData['query']> {
  const all = list === 'all';
  return {
    scope: traceScope(list),
    actor: all ? search.actor : undefined,
    origin: search.origin && capitalized(search.origin),
    outcome: search.outcome && capitalized(search.outcome),
    profile: search.profile,
    from: search.from && startOf(search.from),
    to: search.to && startOf(search.to, 1),
    q: all ? undefined : search.q,
    cursor: search.cursor,
  };
}
