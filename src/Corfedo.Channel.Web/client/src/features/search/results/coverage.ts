import type { ScopeExclusion, SearchPage, Tally } from '../model';
import type { QueryToken } from '../query/syntax';

/*
 * Coverage of the resolved scope: repositories this search would include but could not
 * search (not indexed), decide (a depends_on: or affected_by: filter, by reason) or count (the tally). Only those are reported, never
 * the workspace-wide indexing state.
 */

export type ExclusionQualifier = 'depends_on' | 'affected_by';
export type ExclusionReason = ScopeExclusion['reason'];
type Repositories = {
  count: number;
  /** Canonical names of up to 20 of them. */
  names: string[];
  /** Repository IDs, when the page names them. */
  repositoryIds: string[];
};
export type CoverageItem = Repositories &
  (
    | { kind: 'notIndexed' }
    /** Repositories the search covered and the tally could not count, so the counts are lower bounds. */
    | { kind: 'notCounted' }
    /** Repositories a filter kind could not decide for one reason, with the filter values that left them out. */
    | { kind: ExclusionQualifier; reason: ExclusionReason; values: string[] }
  );

type Wording = {
  /** The toolbar label after the count. */
  label: string;
  /** Why they are left out, for one repository and for several. */
  one: string;
  many: string;
  /** The reason after "1 repository excluded ·" in Search details. */
  detail: string;
};
const wording: Record<ExclusionQualifier, Record<ExclusionReason, Wording>> = {
  depends_on: {
    NotAnalysed: {
      label: 'not analyzed',
      detail: 'not yet analyzed for dependencies',
      one: "Its dependencies are not analyzed yet, so this search can't tell whether it uses the package. It is left out.",
      many: "Their dependencies are not analyzed yet, so this search can't tell whether they use the package. They are left out.",
    },
    Uncertain: {
      label: 'version not checked',
      detail: 'version cannot be checked',
      one: "The version it uses can't be checked against the constraint, so this search can't tell whether it matches. It is left out.",
      many: "The versions they use can't be checked against the constraint, so this search can't tell whether they match. They are left out.",
    },
    NoAccess: {
      label: 'no dependency access',
      detail: 'no dependency access',
      one: "You can't see its dependencies, so this search can't tell whether it uses the package. It is left out.",
      many: "You can't see their dependencies, so this search can't tell whether they use the package. They are left out.",
    },
  },
  affected_by: {
    NotAnalysed: {
      label: 'not scanned',
      detail: 'not yet scanned for vulnerabilities',
      one: "It is not scanned for vulnerabilities yet, so this search can't tell whether the advisory affects it. It is left out.",
      many: "They are not scanned for vulnerabilities yet, so this search can't tell whether the advisory affects them. They are left out.",
    },
    Uncertain: {
      label: 'uncertain',
      detail: 'advisory match is uncertain',
      one: "The version it uses can't be matched to the advisory, so this search can't tell whether the advisory affects it. It is left out.",
      many: "The versions they use can't be matched to the advisory, so this search can't tell whether the advisory affects them. They are left out.",
    },
    NoAccess: {
      label: 'no security access',
      detail: 'no security access',
      one: "You can't see its security findings, so this search can't tell whether the advisory affects it. It is left out.",
      many: "You can't see their security findings, so this search can't tell whether the advisory affects them. They are left out.",
    },
  },
};
const qualifiers = Object.keys(wording) as ExclusionQualifier[];
// Uncertain repositories have evidence closest to what the filter asks, so they lead.
const reasons: ExclusionReason[] = ['Uncertain', 'NotAnalysed', 'NoAccess'];

const listed = (kind: 'notIndexed' | 'notCounted', repositories: { repositoryId: string; repository: string }[]): CoverageItem[] =>
  repositories.length
    ? [
        {
          kind,
          count: repositories.length,
          names: repositories.map((repository) => repository.repository),
          repositoryIds: repositories.map((repository) => repository.repositoryId),
        },
      ]
    : [];

/**
 * The page's coverage items, with the tally's repositories not searched: for a filter in the query first, then the others, the
 * repositories not counted last. A repository the page already reports as not indexed or unavailable is not reported again.
 */
export function coverageItems(page: SearchPage, tokens: QueryToken[], tally?: Tally): CoverageItem[] {
  const ids = new Map(page.repositoryTable.map((repository) => [repository.repositoryId, repository.repository]));
  const reported = new Set(
    page.repositories.filter((repository) => repository.state === 'Unavailable').map((repository) => repository.repositoryId),
  );
  const notSearched = (tally?.notSearched ?? []).filter((repository) => !reported.has(repository.repositoryId));
  const items = listed('notIndexed', [
    ...page.repositories.filter((repository) => repository.failure === 'NotIndexed'),
    ...notSearched.filter((repository) => repository.failure === 'NotIndexed'),
  ]);
  for (const kind of qualifiers)
    for (const reason of reasons) {
      const exclusions = (page.scope?.exclusions ?? []).filter((entry) => entry.qualifier === kind && entry.reason === reason);
      // A repository that several filters of the kind left out for this reason, as in a union of them, counts once.
      const count = page.scope?.exclusionTotals.find((total) => total.qualifier === kind && total.reason === reason)?.repositories ?? 0;
      const repositoryIds = [...new Set(exclusions.flatMap((entry) => entry.repositoryIds))];
      if (count > 0)
        items.push({
          kind,
          reason,
          count,
          repositoryIds,
          names: repositoryIds.flatMap((id) => ids.get(id) ?? []),
          values: [...new Set(exclusions.map((entry) => entry.value))],
        });
    }
  items.push(
    ...listed(
      'notCounted',
      notSearched.filter((repository) => repository.failure !== 'NotIndexed'),
    ),
  );
  const used = new Set(tokens.filter((token) => token.kind === 'filter' && token.text).map((token) => token.filter!.name));
  const first = items.find((item) => (item.kind === 'depends_on' || item.kind === 'affected_by') && used.has(item.kind));
  return first ? [first, ...items.filter((item) => item !== first)] : items;
}

/** Identifies an item among the page's items. */
export const coverageKey = (item: CoverageItem) =>
  item.kind === 'notIndexed' || item.kind === 'notCounted' ? item.kind : `${item.kind}:${item.reason}`;

/** The toolbar label: "4 not indexed", "1 not analyzed", "2 uncertain", "3 not counted". */
export const coverageLabel = (item: CoverageItem) =>
  `${item.count.toLocaleString('en-US')} ${
    item.kind === 'notIndexed' ? 'not indexed' : item.kind === 'notCounted' ? 'not counted' : wording[item.kind][item.reason].label
  }`;

/** Why the repositories are not searched or are left out, in one sentence. */
export function coverageReason(item: CoverageItem) {
  const one = item.count === 1;
  if (item.kind === 'notIndexed')
    return one
      ? 'This repository is not indexed yet, so it is not searched.'
      : 'These repositories are not indexed yet, so they are not searched.';
  if (item.kind === 'notCounted')
    return one
      ? 'This repository could not be counted, so the real counts may be higher.'
      : 'These repositories could not be counted, so the real counts may be higher.';
  const text = wording[item.kind][item.reason];
  return one ? text.one : text.many;
}

/** The reason a depends_on: or affected_by: value left repositories out, as Search details lists it. */
export const exclusionDetail = (entry: ScopeExclusion) =>
  wording[entry.qualifier as ExclusionQualifier]?.[entry.reason].detail ?? 'cannot be decided';
