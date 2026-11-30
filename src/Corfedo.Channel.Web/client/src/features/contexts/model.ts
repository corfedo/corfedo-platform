import type { BrowserContextOwner } from '../../api/generated';
import { writeFilter } from '../search/query/lexer';
import { readQuery, scopeQualifiers, scopeUnions } from '../search/query/syntax';

export const ownerLabels: Record<BrowserContextOwner, string> = { Personal: 'Yours', Workspace: 'Workspace' };

/** The most repositories a context holds. */
export const maximumRepositories = 1000;

/** The `context:` filter for a context name, quoted when the name has spaces, as completion inserts it. */
export function contextFilter(name: string) {
  return writeFilter('context', name);
}

/**
 * The query that lists the repositories a search query's scope selects: its scope filters and unions as written, a whole-text union in
 * parentheses, with `type:repo`. Scope filters apply to the whole query, so the other terms do not change which repositories it includes.
 */
export function scopeListing(query: string) {
  const tokens = readQuery(query);
  const whole = scopeUnions(tokens).some((union) => union.whole);
  const filters = scopeQualifiers(tokens)
    .filter((qualifier) => qualifier.scope)
    .map((qualifier) => query.slice(qualifier.from, qualifier.to));
  return [...(whole ? [`(${filters[0]})`] : filters), 'type:repo'].join(' ');
}

/** Whether Search details offers Save as context: the query has a scope filter and its scope includes 1 to the most a context holds. */
export function canSaveScope(query: string, includedCount: number) {
  return (
    includedCount >= 1 && includedCount <= maximumRepositories && scopeQualifiers(readQuery(query)).some((qualifier) => qualifier.scope)
  );
}

/** The repositories to add and remove to turn the saved list into the draft. */
export function repositoryChanges(saved: readonly string[], draft: readonly string[]) {
  return { add: draft.filter((id) => !saved.includes(id)), remove: saved.filter((id) => !draft.includes(id)) };
}
