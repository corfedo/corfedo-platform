import { useEffect, useRef, useState, type ReactNode } from 'react';
import { MinusIcon } from 'lucide-react';
import { LanguageIcon } from '@/lib/code-icons/CodeIcons';
import { languageName } from '@/lib/languages';
import { ForgeIcon } from '../../repositories/parts';
import { countText, pageCounts, type SearchPage, type SearchRepository, type Tally } from '../model';
import { nameParts, severalOwners, shortName } from '../repositories';
import { cn } from '@/lib/utils';

/** The facet values the query text selects: included and excluded repository names, lowercase owners and the language. */
export type FacetSelection = {
  repositories: ReadonlySet<string>;
  excluded: ReadonlySet<string>;
  owners: ReadonlySet<string>;
  language?: string;
};
export type FacetActions = {
  repository: (name: string) => void;
  exclude: (name: string) => void;
  owner: (owner: string) => void;
  language: (language: string) => void;
};

const shown = 10;
/** Rows by count, highest first, then by value; rows without counts keep their order. */
export const byCount = <T extends { value: string; count?: number }>(rows: T[]) =>
  rows.every((row) => row.count !== undefined) ? [...rows].sort((a, b) => b.count! - a.count! || a.value.localeCompare(b.value)) : rows;

type Row = {
  key: string;
  label: string;
  title?: string;
  icon: ReactNode;
  count?: number;
  selected: boolean;
  excluded?: boolean;
  onSelect: () => void;
  onExclude?: () => void;
  excludeLabel?: string;
};

/**
 * Facets: Repositories with the forge icon and the short name, Owners when there are two or more or one is selected, and Languages,
 * counted by the tally or, for symbols, by the page's declaration totals; incomplete counts are lower bounds.
 * Clicking a row includes it by editing the filters in the query text; "−" excludes a repository, which then stays in the list struck
 * through. Without counts (the tally failed, or type:repo) the rows are those of the page's results without counts.
 */
export function Facets({
  page,
  tally,
  table,
  selection,
  actions,
}: {
  page: SearchPage;
  tally?: Tally;
  table: ReadonlyMap<string, SearchRepository>;
  selection: FacetSelection;
  actions: FacetActions;
}) {
  const counts = pageCounts(page, tally);
  const lowerBound = !!counts && !counts.complete;
  const fromResults = (key: (result: SearchPage['results'][number]) => string | undefined) =>
    [...new Set(page.results.map(key).filter((value): value is string => !!value))].map((value) => ({ value, count: undefined }));
  const repositories: { value: string; count?: number }[] = counts
    ? byCount(counts.repositories.map((row) => ({ value: row.repository, count: row.count })))
    : fromResults((result) => result.repository);
  const excluded = [...selection.excluded].filter((name) => !repositories.some((row) => row.value === name));
  const qualified = severalOwners([...repositories.map((row) => row.value), ...excluded], table);
  const repositoryRows: Row[] = [
    ...repositories.map((row) => ({
      key: row.value,
      label: shortName(row.value, qualified, table),
      title: row.value,
      icon: <ForgeIcon provider={nameParts(row.value, table).provider ?? ''} className="size-4" />,
      count: row.count,
      selected: selection.repositories.has(row.value),
      excluded: selection.excluded.has(row.value),
      onSelect: () => (selection.excluded.has(row.value) ? actions.exclude(row.value) : actions.repository(row.value)),
      onExclude: () => actions.exclude(row.value),
      excludeLabel: `Exclude ${shortName(row.value, qualified, table)}`,
    })),
    ...excluded.map((name) => ({
      key: name,
      label: shortName(name, qualified, table),
      title: name,
      icon: <ForgeIcon provider={nameParts(name, table).provider ?? ''} className="size-4" />,
      selected: false,
      excluded: true,
      onSelect: () => actions.exclude(name),
    })),
  ];
  const owners = new Map<string, number>();
  for (const row of repositories) {
    const owner = nameParts(row.value, table).owner;
    if (owner) owners.set(owner, (owners.get(owner) ?? 0) + (row.count ?? 0));
  }
  // Selected owners no result has stay listed, without a count, so they can be cleared.
  const ownerRows = [
    ...byCount([...owners].map(([value, count]) => ({ value, count }))),
    ...[...selection.owners]
      .filter((owner) => ![...owners.keys()].some((value) => value.toLowerCase() === owner))
      .map((value) => ({ value, count: undefined })),
  ];
  const languages: { value: string; count?: number }[] = counts
    ? byCount(counts.languages.map((row) => ({ value: row.language.toLowerCase(), count: row.count })))
    : fromResults((result) => (result.kind === 'Repository' ? undefined : result.language));
  const coarse = 'pointer-coarse:hidden';
  return (
    <nav aria-label="Filters" className="grid grid-cols-1 gap-5">
      {repositoryRows.length > 0 && (
        <FacetGroup
          title="Repositories"
          rows={repositoryRows}
          lowerBound={lowerBound}
          footer={
            <>
              <span className={coarse}>Click to include · − to exclude</span>
              <span className="pointer-fine:hidden">Tap to include · − to exclude</span>
            </>
          }
        />
      )}
      {(owners.size > 1 || selection.owners.size > 0) && (
        <FacetGroup
          title="Owners"
          rows={ownerRows.map(({ value: owner, count }) => ({
            key: owner,
            label: owner,
            icon: undefined,
            count: counts ? count : undefined,
            selected: selection.owners.has(owner.toLowerCase()),
            onSelect: () => actions.owner(owner),
          }))}
          lowerBound={lowerBound}
        />
      )}
      {languages.length > 0 && (
        <FacetGroup
          title="Languages"
          rows={languages.map((row) => ({
            key: row.value,
            label: languageName(row.value),
            icon: <LanguageIcon language={row.value} />,
            count: row.count,
            selected: selection.language === row.value,
            onSelect: () => actions.language(row.value),
          }))}
          lowerBound={lowerBound}
        />
      )}
    </nav>
  );
}

function FacetGroup({ title, rows, lowerBound, footer }: { title: string; rows: Row[]; lowerBound: boolean; footer?: ReactNode }) {
  const [all, setAll] = useState(false);
  const visible = all ? rows : rows.slice(0, shown);
  // Focus stays on the row that was used: excluding removes its "−", and new results can move the row.
  const list = useRef<HTMLUListElement>(null);
  const used = useRef<string>(undefined);
  const use = (row: Row, action: () => void) => {
    used.current = row.key;
    action();
  };
  useEffect(() => {
    const focused = document.activeElement;
    // Focus the user moved elsewhere ends it.
    if (focused && focused !== document.body) {
      if (!list.current?.contains(focused)) used.current = undefined;
      return;
    }
    if (!used.current) return;
    [...(list.current?.querySelectorAll<HTMLElement>('[data-facet]') ?? [])]
      .find((element) => element.dataset.facet === used.current)
      ?.focus();
  }, [rows]);
  // One grid: the label column shrinks, then the count column, then the exclusion column, aligned across every row.
  return (
    <section className="grid grid-cols-1 gap-1">
      <h2 className="px-2 text-xs font-medium text-muted-foreground">{title}</h2>
      <ul ref={list} className="grid grid-cols-[minmax(0,1fr)_auto_auto]">
        {visible.map((row) => (
          <li
            key={row.key}
            className="group/row col-span-3 grid grid-cols-subgrid items-center rounded-md hover:bg-accent focus-within:bg-accent"
          >
            <button
              type="button"
              data-facet={row.key}
              aria-pressed={row.selected}
              onClick={() => use(row, row.onSelect)}
              title={row.title}
              className={cn(
                'col-span-2 grid h-7 min-w-0 grid-cols-subgrid items-center rounded-md px-2 text-left focus-visible:-outline-offset-2 pointer-coarse:h-10',
                row.selected && 'bg-selected font-medium',
              )}
            >
              <span className="flex min-w-0 items-center gap-2">
                {row.icon && <span className="grid size-4 shrink-0 place-items-center">{row.icon}</span>}
                <span
                  className={cn(
                    'min-w-0 truncate',
                    title === 'Languages' ? '' : 'font-mono text-code',
                    row.excluded && 'text-muted-foreground line-through',
                  )}
                >
                  {row.label}
                </span>
              </span>
              <span className="pl-3 text-right text-xs text-muted-foreground tabular">
                {row.excluded ? 'excluded' : row.count !== undefined && countText(row.count, lowerBound)}
              </span>
            </button>
            <span className="grid size-7 place-items-center pointer-coarse:size-10">
              {row.onExclude && !row.excluded && (
                <button
                  type="button"
                  aria-label={row.excludeLabel}
                  title={row.excludeLabel}
                  onClick={() => use(row, row.onExclude!)}
                  className="grid size-6 place-items-center rounded-sm text-muted-foreground hover:bg-background hover:text-foreground pointer-fine:not-group-hover/row:not-group-focus-within/row:opacity-0 pointer-coarse:size-10"
                >
                  <MinusIcon className="size-3.5" aria-hidden="true" />
                </button>
              )}
            </span>
          </li>
        ))}
      </ul>
      {rows.length > shown && (
        <button
          type="button"
          onClick={() => setAll(!all)}
          className="h-7 rounded-md px-2 text-left text-xs text-muted-foreground hover:bg-accent hover:text-foreground pointer-coarse:h-10"
        >
          {all ? 'Show fewer' : `Show ${rows.length - shown} more`}
        </button>
      )}
      {footer && <p className="px-2 text-xs text-muted-foreground">{footer}</p>}
    </section>
  );
}
