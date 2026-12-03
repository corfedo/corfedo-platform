import { useState, type ComponentProps, type ReactNode } from 'react';
import { Link } from '@tanstack/react-router';
import { ListFilterIcon, XIcon } from 'lucide-react';
import { CorfedoMark } from '../../../components/corfedo/brand/CorfedoMark';
import { canSaveScope, ownerLabels } from '../../contexts/model';
import { SaveContextDialog } from '../../contexts/SaveContextDialog';
import { packageToken, parsePackageFilter, type PackageKey } from '../../security/model';
import { countText, ignoredFields, pageCounts, type IgnoredScope, type ScopeExclusion, type SearchPage, type Tally } from '../model';
import { topLevel, type QueryToken } from '../query/syntax';
import { shortName } from '../repositories';
import { coverageKey, coverageLabel, coverageReason, exclusionDetail, type CoverageItem } from './coverage';
import { QueryTimeDetails, QueryTimeTrigger } from './Diagnostics';
import { Button } from '@/components/ui/button';
import { Collapsible } from '@/components/ui/collapsible';
import { Popover, PopoverContent, PopoverTrigger } from '@/components/ui/popover';
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip';
import { cn } from '@/lib/utils';
import { repositoryParam } from '../../repositories/address';

const number = (value: number) => value.toLocaleString('en-US');
const plural = (value: number, one: string, many: string) => `${number(value)} ${value === 1 ? one : many}`;
export const seconds = (milliseconds: number) => (milliseconds < 1000 ? `${milliseconds} ms` : `${(milliseconds / 1000).toFixed(2)} s`);

/**
 * The count line: "2,175 files in 7 repositories" from the tally, "134 symbols in 22 repositories" from a symbol page's totals, with a
 * trailing + while they are incomplete ("2,175+ files in 7+ repositories"), and "3 repositories" for select:repo. Without counts (the
 * tally failed, or type:repo) it counts the page's results, a lower bound when more pages follow or the page is not the first.
 */
export function countLine(page: SearchPage, tally?: Tally, firstPage = true) {
  const counted = (value: number, lowerBound: boolean, one: string, many: string) =>
    `${countText(value, lowerBound)} ${value === 1 && !lowerBound ? one : many}`;
  const counts = pageCounts(page, tally);
  const partial = !!page.continuation || !firstPage;
  if (page.resultType === 'Repository')
    return counts
      ? counted(counts.repositories.length, !counts.complete, 'repository', 'repositories')
      : counted(page.results.length, partial, 'repository', 'repositories');
  const [one, many] = page.resultType === 'Symbol' ? ['symbol', 'symbols'] : ['file', 'files'];
  if (counts)
    return `${counted(counts.total, !counts.complete, one, many)} in ${counted(counts.repositories.length, !counts.complete, 'repository', 'repositories')}`;
  const repositories = new Set(page.results.map((result) => result.repositoryId)).size;
  return `${counted(page.results.length, partial, one, many)} in ${counted(repositories, partial, 'repository', 'repositories')}`;
}

/** How Search details says the results are ordered, by result type. */
export function ordering(page: SearchPage) {
  switch (page.resultType) {
    case 'Symbol':
      return 'Symbols whose names match the words, in any order and naming style.';
    case 'Repository':
      return 'Repositories that match the query.';
    case 'Path':
      return 'Files whose paths match the query.';
    default:
      return 'Files that use your words in their code, symbol names and paths come first.';
  }
}

/** A `depends_on:` filter's package, without its version constraint, or an `affected_by:` filter's advisory: the pages Search details opens. */
export type DependencyEntry = { text: string; package?: PackageKey; advisory?: string };

/** The query's `depends_on:` and `affected_by:` filters that name a package or an advisory. */
export function dependencyEntries(query: string, tokens: QueryToken[]): DependencyEntry[] {
  return topLevel(tokens).flatMap((token): DependencyEntry[] => {
    if (token.kind !== 'filter' || !token.text) return [];
    const field = token.filter!.name;
    const value = token.text;
    const text = query.slice(token.from, token.to);
    if (field === 'affected_by') return [{ text, advisory: value }];
    if (field !== 'depends_on') return [];
    const key = filterPackage(value);
    return key ? [{ text, package: key }] : [];
  });
}

/** The package a `depends_on:` value names, without its version constraint. */
function filterPackage(value: string) {
  // A scoped npm name starts with `@`, so the version constraint starts at the next one.
  const slash = value.indexOf('/');
  const at = value.indexOf('@', slash + 2);
  return parsePackageFilter(at > 0 ? value.slice(0, at) : value);
}

/**
 * Where the repositories a filter could not decide can be checked: the advisory or package page for uncertain matches of one filter value,
 * Security or Repositories for those not analyzed yet, and nothing without access.
 */
function exclusionAction(item: Extract<CoverageItem, { reason: unknown }>) {
  if (item.reason === 'NoAccess') return null;
  const [value] = item.values.length === 1 ? item.values : [];
  if (item.kind === 'affected_by')
    return item.reason === 'Uncertain' && value ? (
      <Link to="/security/advisories/$advisoryId" params={{ advisoryId: value }} className="font-medium link">
        Open advisory
      </Link>
    ) : (
      <Link to="/security" className="font-medium link">
        Open in Security
      </Link>
    );
  const key = item.reason === 'Uncertain' && value ? filterPackage(value) : undefined;
  return key ? (
    <Link to="/security/packages/$packageId" params={{ packageId: packageToken(key) }} className="font-medium link">
      Open package
    </Link>
  ) : (
    <Link to="/repositories" className="font-medium link">
      Open in Repositories
    </Link>
  );
}

/** A dotted button that opens a popover, as Details and the coverage item are. */
const dotted =
  'inline-flex items-center gap-1 rounded-sm whitespace-nowrap underline decoration-dotted underline-offset-4 hover:text-foreground pointer-coarse:min-h-10';

/** The coverage item: the number of repositories not searched or left out, with their names, the reason and one action. */
export function CoverageButton({
  item,
  indexer,
  table,
}: {
  item: CoverageItem;
  indexer: boolean;
  table?: ReadonlyMap<string, { repositoryId: string }>;
}) {
  const one = item.count === 1;
  const id = one ? (item.repositoryIds[0] ?? table?.get(item.names[0])?.repositoryId) : undefined;
  const action =
    item.kind === 'notCounted'
      ? null
      : item.kind === 'notIndexed'
        ? indexer &&
          (id ? (
            <Link
              to="/repositories/$repository"
              params={{ repository: repositoryParam({ repositoryId: id, name: item.names[0] ?? id }) }}
              className="font-medium link"
            >
              Index it
            </Link>
          ) : (
            <Link to="/repositories" search={{ status: 'not-indexed' }} className="font-medium link">
              {one ? 'Index it' : 'Index them'}
            </Link>
          ))
        : exclusionAction(item);
  const qualified = new Set(item.names.map((name) => name.split('/').slice(1, -1).join('/'))).size > 1;
  return (
    <Popover>
      <PopoverTrigger asChild>
        <button type="button" className={dotted}>
          {coverageLabel(item)}
        </button>
      </PopoverTrigger>
      <PopoverContent align="end" className="grid w-[min(24rem,calc(100vw-2rem))] gap-2 p-3 text-sm">
        <p>{coverageReason(item)}</p>
        {item.names.length > 0 && (
          <ul className="grid gap-0.5 font-mono text-code text-muted-foreground">
            {item.names.map((name) => (
              <li key={name} className="truncate" title={name}>
                {shortName(name, qualified)}
              </li>
            ))}
            {item.count > item.names.length && <li className="font-sans text-xs">and {number(item.count - item.names.length)} more</li>}
          </ul>
        )}
        {action && <div>{action}</div>}
      </PopoverContent>
    </Popover>
  );
}

/** Search details: how results are ordered, the syntax reminder, the searched repositories and time, scope and work. */
function SearchDetails({
  page,
  pageNumber,
  others,
  entries,
  onSave,
}: {
  page: SearchPage;
  pageNumber: number;
  others: CoverageItem[];
  entries: DependencyEntry[];
  onSave?: () => void;
}) {
  const { coverage } = page;
  const searched = coverage.total - coverage.unavailable;
  // Repositories not indexed are the coverage item's, not failures.
  const unavailable = page.repositories.filter(
    (repository) => repository.state === 'Unavailable' && repository.failure !== 'NotIndexed',
  ).length;
  const time = seconds(page.elapsedMs);
  return (
    <div className="grid gap-3">
      <div className="grid gap-1">
        <h2 className="font-medium">Search details</h2>
        <p className="text-muted-foreground">{ordering(page)}</p>
        <p className="text-muted-foreground">Quotes match a phrase. /…/ matches a pattern. AND, OR and NOT combine conditions.</p>
      </div>
      <Collapsible className="grid gap-1 border-t pt-3 text-xs">
        <p className="tabular">
          Searched {plural(searched, 'repository', 'repositories')} in {page.diagnostics ? <QueryTimeTrigger label={time} /> : time}
        </p>
        <dl className="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1.5 pt-1">
          {page.scope && (
            <Detail term="Scope">
              <ScopeDetails page={page} onSave={onSave} />
            </Detail>
          )}
          {entries.map((entry) => (
            <Detail key={entry.text} term={entry.package ? 'Package' : 'Advisory'}>
              <span className="flex flex-wrap items-baseline gap-x-2">
                <code className="min-w-0 font-mono [overflow-wrap:anywhere]">{entry.text}</code>
                {entry.package ? (
                  <Link to="/security/packages/$packageId" params={{ packageId: packageToken(entry.package) }} className="font-medium link">
                    Open package
                  </Link>
                ) : (
                  <Link to="/security/advisories/$advisoryId" params={{ advisoryId: entry.advisory! }} className="font-medium link">
                    Open advisory
                  </Link>
                )}
              </span>
            </Detail>
          ))}
          {(coverage.partial > 0 || unavailable > 0) && (
            <Detail term="Repositories">
              <span className="tabular">
                {[coverage.partial > 0 && `${number(coverage.partial)} partial`, unavailable > 0 && `${number(unavailable)} unavailable`]
                  .filter(Boolean)
                  .join(', ')}
              </span>
            </Detail>
          )}
          {others.map((item) => (
            <Detail key={coverageKey(item)} term="Also">
              <span>{coverageLabel(item)}</span>
            </Detail>
          ))}
          {page.execution && (
            <>
              <Detail term="Shards searched">
                <span className="tabular">{number(page.execution.artifactsExamined)}</span>
              </Detail>
              <Detail term="Work">
                <span className="tabular">{number(page.execution.workUnits)} units</span>
              </Detail>
            </>
          )}
          <Detail term="Page">
            <span className="tabular">{pageNumber}</span>
          </Detail>
        </dl>
        {page.diagnostics && <QueryTimeDetails elapsedMs={page.elapsedMs} diagnostics={page.diagnostics} />}
      </Collapsible>
    </div>
  );
}

/** Details, which opens Search details; they can save the scope of `query` as a context. */
export function DetailsButton({
  page,
  query,
  pageNumber,
  others,
  entries,
}: {
  page: SearchPage;
  query: string;
  pageNumber: number;
  others: CoverageItem[];
  entries: DependencyEntry[];
}) {
  const [open, setOpen] = useState(false);
  const [saving, setSaving] = useState<string>();
  const onSave =
    page.scope && canSaveScope(query, page.scope.includedCount)
      ? () => {
          setOpen(false);
          setSaving(query);
        }
      : undefined;
  return (
    <>
      <Popover open={open} onOpenChange={setOpen}>
        <PopoverTrigger asChild>
          <button type="button" className={dotted}>
            Details
          </button>
        </PopoverTrigger>
        <PopoverContent
          align="end"
          className={cn(
            'max-h-[70vh] overflow-y-auto p-4 text-sm',
            page.diagnostics ? 'w-[min(32rem,calc(100vw-2rem))]' : 'w-[min(22rem,calc(100vw-2rem))]',
          )}
        >
          <SearchDetails page={page} pageNumber={pageNumber} others={others} entries={entries} onSave={onSave} />
        </PopoverContent>
      </Popover>
      {saving !== undefined && <SaveContextDialog query={saving} onClose={() => setSaving(undefined)} />}
    </>
  );
}

function Detail({ term, children }: { term: string; children: ReactNode }) {
  return (
    <>
      <dt className="text-muted-foreground">{term}</dt>
      <dd className="min-w-0">{children}</dd>
    </>
  );
}

/** For example "1 repository excluded · not yet analyzed for dependencies". */
export const exclusionText = (entry: ScopeExclusion) =>
  `${plural(entry.repositories, 'repository', 'repositories')} excluded · ${exclusionDetail(entry)}`;

const ignoredText = (entry: IgnoredScope) => `${entry.excluded ? '−' : ''}${ignoredFields[entry.kind]} ${entry.value ?? 'unnamed'}`;

/**
 * The resolved scope: the saved contexts it used, how many repositories it includes and excludes, ignored selections and the repositories
 * depends_on: and affected_by: could not decide, with Save as context when the scope can be saved.
 */
function ScopeDetails({ page, onSave }: { page: SearchPage; onSave?: () => void }) {
  const scope = page.scope!;
  return (
    <ul className="grid gap-1">
      {scope.contexts.map((context) => (
        <li key={context.contextId}>
          <Link to="/account/contexts/$contextId" params={{ contextId: context.contextId }} className="font-mono hover:underline">
            context {context.name}
          </Link>
          <span className="text-muted-foreground"> · {ownerLabels[context.owner]}</span>
        </li>
      ))}
      <li className="tabular">
        {plural(scope.includedCount, 'repository', 'repositories')} included
        {scope.excludedCount > 0 && <span className="text-muted-foreground"> · {number(scope.excludedCount)} excluded</span>}
      </li>
      {scope.ignored.map((entry) => (
        <li key={ignoredText(entry)}>
          <span className="font-mono">{ignoredText(entry)}</span>
          <span className="text-muted-foreground"> · {entry.kind === 'Context' ? 'No access' : 'Matches no repository'}</span>
        </li>
      ))}
      {scope.exclusions.map((entry) => (
        <li key={`${entry.qualifier}:${entry.negated}:${entry.value}:${entry.reason}`}>
          <span className="font-mono">
            {entry.negated ? '-' : ''}
            {entry.qualifier}:{entry.value}
          </span>
          <span className="text-muted-foreground"> · {exclusionText(entry)}</span>
        </li>
      ))}
      {onSave && (
        <li>
          <button type="button" className="font-medium link" onClick={onSave}>
            Save as context
          </button>
        </li>
      )}
    </ul>
  );
}

/** Code and Symbols: another view of the query text, where Symbols is `type:symbol`. Pressed buttons, because each edits the query. */
export function ResultTabs({ symbols, onSelect }: { symbols: boolean; onSelect: (symbols: boolean) => void }) {
  const tab = (label: string, active: boolean, next: boolean) => (
    <button
      type="button"
      aria-pressed={active}
      onClick={() => !active && onSelect(next)}
      className={cn(
        '-mb-px flex h-10 items-center border-b-2 px-0.5 text-sm transition-colors duration-150 ease-out',
        active ? 'border-primary-accent font-medium text-foreground' : 'border-transparent text-muted-foreground hover:text-foreground',
      )}
    >
      {label}
    </button>
  );
  return (
    <div role="group" aria-label="Result type" className="flex gap-5">
      {tab('Code', !symbols, false)}
      {tab('Symbols', symbols, true)}
    </div>
  );
}

/** Ask about this search, or about the selected files with Clear right after it. `size` follows the toolbar's width. */
export function AskButton({
  selected,
  size,
  onAsk,
  onClear,
}: {
  selected: number;
  size: 'full' | 'short' | 'icon';
  onAsk: () => void;
  onClear: () => void;
}) {
  const full = selected ? `Ask about ${number(selected)} selected` : 'Ask about this search';
  const label = size === 'full' ? full : size === 'short' ? (selected ? `Ask about ${number(selected)}` : 'Ask') : undefined;
  const ask = (
    <Button variant="outline" size={label ? 'sm' : 'icon-sm'} onClick={onAsk} aria-label={full}>
      <CorfedoMark className="size-3.5 text-primary-accent" />
      {label}
    </Button>
  );
  return (
    <span className="flex shrink-0 items-center gap-0.5">
      {size === 'full' ? (
        ask
      ) : (
        <Tooltip>
          <TooltipTrigger asChild>{ask}</TooltipTrigger>
          <TooltipContent>{full}</TooltipContent>
        </Tooltip>
      )}
      {selected > 0 && (
        <Tooltip>
          <TooltipTrigger asChild>
            <Button variant="ghost" size="icon-sm" className="text-muted-foreground" aria-label="Clear selection" onClick={onClear}>
              <XIcon />
            </Button>
          </TooltipTrigger>
          <TooltipContent>Clear selection</TooltipContent>
        </Tooltip>
      )}
    </span>
  );
}

export function FiltersButton({ count, ...button }: { count: number } & ComponentProps<typeof Button>) {
  return (
    <Button variant="outline" size="sm" {...button}>
      <ListFilterIcon />
      Filters{count > 0 && <span className="rounded-full bg-muted px-1.5 text-xs tabular">{count}</span>}
    </Button>
  );
}

/** A skeleton bar for the count line while the first page or the tally loads. */
export const CountSkeleton = () => (
  <span aria-hidden="true" className="h-4 w-56 animate-pulse rounded-sm bg-muted motion-reduce:animate-none" />
);
