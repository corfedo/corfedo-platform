import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type ReactNode, type RefObject } from 'react';
import { keepPreviousData, useQuery } from '@tanstack/react-query';
import { Link, useNavigate, useRouteContext, useRouter, useRouterState, useSearch } from '@tanstack/react-router';
import { ChevronLeftIcon, ChevronRightIcon } from 'lucide-react';
import { capture } from '../../app/analytics';
import { useSecurityScope } from '../../app/context';
import { useAskCorfedo } from '../../components/corfedo/AskCorfedo';
import { fileReference, type ContextReference } from '../../components/corfedo/Context';
import { PreviewHost, usePreview } from '../../components/corfedo/PreviewHost';
import { ResizeHandle, usePanelWidth } from '../../components/corfedo/ResizeHandle';
import { Brand, Failure } from '../../components/Primitives';
import { tenantQuery } from '../access/queries';
import { summaryQuery } from '../repositories/data/queries';
import { reach } from '../repositories/model';
import { searchQuery, tallyQuery } from './data/queries';
import { Landing } from './Landing';
import type { ByteRange, FileResult, HistoryEntry, SearchPage as Page, SearchRequest } from './model';
import { SearchPreview } from './preview/SearchPreview';
import { nameParts, repositoryTable, severalOwners, shortName } from './repositories';
import { QueryBar } from './query/QueryBar';
import type { QueryEditorHandle } from './query/QueryEditor';
import {
  countsFiles,
  excludedRepositories,
  lookupWords,
  narrow,
  removeTokens,
  selectedLanguage,
  selectedRepositories,
  selectedValues,
  showsSymbols,
  toggleExcludedRepository,
  toggleLanguage,
  toggleOwner,
  toggleRepository,
  withOneWord,
  withSymbols,
  type Narrowing,
} from './query/edit';
import { matchesCase, readQuery, scopeQualifiers } from './query/syntax';
import { coverageItems, coverageReason } from './results/coverage';
import { Facets, type FacetActions, type FacetSelection } from './results/Facets';
import { Notice, pageNotice } from './results/Notice';
import { fileKey, Results, SkeletonRows, type ResultActions } from './results/Results';
import {
  AskButton,
  countLine,
  CountSkeleton,
  CoverageButton,
  DetailsButton,
  FiltersButton,
  dependencyEntries,
  ResultTabs,
} from './results/Toolbar';
import { decodePreview, previewToken, type PreviewTarget, type SearchParams } from './url';
import { Button } from '@/components/ui/button';
import { Popover, PopoverContent, PopoverTrigger } from '@/components/ui/popover';
import { Sheet, SheetContent, SheetDescription, SheetHeader, SheetTitle, SheetTrigger } from '@/components/ui/sheet';
import { cn } from '@/lib/utils';
import { repositoryParam } from '../repositories/address';

const askLimit = 20;
/** Symbols offers "Look up one word instead" below this many results. */
const fewSymbols = 5;
const facetBounds = { initial: 264, min: 208, max: 480 };
// The scroll column's width the results keep beside the facet column: its padding, the column gap and 648 px of results.
const resultsMinWidth = 728;
const editable = (target: EventTarget | null) =>
  target instanceof Element && !!target.closest('input, textarea, select, [contenteditable="true"], .cm-editor');

/**
 * Search: the query text, which holds the scope and filters, lives in the URL; the results and the
 * tally, which counts them for the count line and the facets, load independently; the preview opens over the results. Submitting
 * changes the URL, typing does not, and every scope action edits the text and submits it. Before a query the logo and the query
 * field sit centred above the landing, and with one the field is pinned at the top. It is one field in both places, so it keeps its
 * text and focus when the first query is submitted.
 */
export function SearchPage() {
  const scope = useSecurityScope();
  const params = useSearch({ from: '/workspace/search' }) as SearchParams;
  const navigate = useNavigate();
  const router = useRouter();
  const pageNumber = useRouterState({ select: (state) => state.location.state.searchPage }) ?? 1;
  const editor = useRef<QueryEditorHandle>(null);
  const examples = useRouteContext({ from: '__root__' }).parts.searchExamples;

  const q = params.q ?? '';
  const tenant = useQuery(tenantQuery(scope)).data;
  const diagnostics = tenant?.searchDiagnosticsAllowed ?? false;
  const indexer = tenant?.repositoryPermissions.includes('IndexingWrite') ?? false;
  const summary = useQuery(summaryQuery(scope)).data;
  const searchable = summary ? reach(summary).searchable : undefined;
  const request = useMemo<SearchRequest | undefined>(
    () => (q ? { query: q, continuation: params.page, recordHistory: true, diagnostics } : undefined),
    [q, params.page, diagnostics],
  );
  const requestKey = q;

  const go = useCallback(
    (next: Partial<SearchParams>, options: { replace?: boolean; page?: number } = {}) =>
      navigate({
        to: '/search',
        replace: options.replace,
        state: { searchPage: options.page },
        search: (current: SearchParams) =>
          Object.fromEntries(
            Object.entries({ ...current, ...next }).filter(([, value]) => value !== undefined && value !== ''),
          ) as SearchParams,
      }),
    [navigate],
  );
  /** A new submission: the first page of the changed query, with the preview closed. */
  const submit = useCallback((next: Partial<SearchParams>) => go({ ...next, page: undefined, preview: undefined }), [go]);

  // Scope lives in the query text: facets, menus and Search within edit it. The tally counts the files of the query for the count line
  // and the facets; symbol and repository-name searches have none.
  const tokens = useMemo(() => readQuery(q), [q]);
  const qualifiers = useMemo(() => scopeQualifiers(tokens), [tokens]);
  const symbols = useMemo(() => showsSymbols(tokens), [tokens]);
  const results = useQuery({
    ...searchQuery(scope, request ?? { query: '', recordHistory: false }),
    enabled: !!request,
    placeholderData: keepPreviousData,
  });
  const counted = !!q && countsFiles(tokens);
  const tally = useQuery({ ...tallyQuery(scope, q), enabled: counted, placeholderData: keepPreviousData });
  const response = request ? results.data : undefined;
  const page = response?.ok ? response.page : undefined;
  const failure = response && !response.ok ? response.failure : undefined;
  const syntax = failure?.kind === 'syntax' ? failure : undefined;
  const stale = results.isPlaceholderData || (results.isFetching && !results.isPending);
  const busy = !!request && results.isFetching;
  // The counts of the shown results: the previous query's while its results stay shown, then this query's once its tally arrives. A
  // tally that fails or is still running never holds back the results; without one the page counts its results, and a search
  // without results needs none. A symbol page carries its own totals.
  const tallied = counted && !!page && page.resultType !== 'Symbol' && (page.results.length > 0 || !!page.continuation);
  const counts = tallied && (stale || !tally.isPlaceholderData) ? tally.data : undefined;
  const counting = tallied && !stale && tally.isFetching && (tally.isPlaceholderData || !tally.data);

  // A continuation that no longer applies restarts at the first page and says why.
  const [restarted, setRestarted] = useState<string>();
  useEffect(() => {
    if (failure?.kind !== 'continuation') return;
    setRestarted(requestKey);
    go({ page: undefined }, { replace: true });
  }, [failure, requestKey, go]);

  const submitQuery = useCallback((text: string) => submit({ q: text || undefined }), [submit]);
  const narrowTo = useCallback((narrowing: Narrowing) => submitQuery(narrow(q, narrowing)), [submitQuery, q]);
  const clearScope = () => submitQuery(removeTokens(q, qualifiers));

  // Repository names: the page's table names them, owner-qualified when the shown repositories span several owners.
  const table = useMemo(() => repositoryTable(page?.repositoryTable ?? []), [page]);
  const qualified = useMemo(() => severalOwners([...table.keys()], table), [table]);
  const repositoryName = useCallback((canonical: string) => shortName(canonical, qualified, table), [qualified, table]);
  const provider = useCallback((canonical: string) => nameParts(canonical, table).provider, [table]);
  const repositoryDetails = useCallback((canonical: string) => table.get(canonical), [table]);
  const unitName = useCallback(
    (canonical: string) => ({ label: repositoryName(canonical), provider: provider(canonical) }),
    [repositoryName, provider],
  );

  // Selection of files for "Ask about N selected"; it belongs to one submitted query.
  const [selection, setSelection] = useState<{ key: string; files: Set<string> }>({ key: requestKey, files: new Set() });
  const selected = selection.key === requestKey ? selection.files : new Set<string>();
  const toggleSelected = useCallback(
    (key: string) =>
      setSelection((current) => {
        const files = new Set(current.key === requestKey ? current.files : []);
        if (files.has(key)) files.delete(key);
        else if (files.size < askLimit) files.add(key);
        return { key: requestKey, files };
      }),
    [requestKey],
  );
  const askButton = useRef<HTMLSpanElement>(null);
  const clearSelection = () => {
    setSelection({ key: requestKey, files: new Set() });
    askButton.current?.querySelector('button')?.focus();
  };

  // Ask opens a new conversation draft with the search reference; it attaches files only when the user selected them.
  const ask = useAskCorfedo();
  const resultReference = (result: FileResult): ContextReference[] => {
    const chunk = result.contentMatch?.chunks[0];
    const lines = chunk && ([chunk.lines.start, chunk.lines.end] as [number, number]);
    return result.revision ? [fileReference(result.repository, result.path, lines, result.repositoryId, result.revision)] : [];
  };
  const searchReference = (text = q): ContextReference => {
    const label = text.length > 80 ? `${text.slice(0, 79)}…` : text;
    return {
      source: `search:${JSON.stringify([text])}`,
      kind: 'search',
      label,
      title: `Search: ${text}`,
      target: { kind: 'search', text, caseSensitive: matchesCase(readQuery(text)), label },
    };
  };
  const askAboutSearch = () => {
    const files = (page?.results ?? []).filter((result): result is FileResult => result.kind === 'File' && selected.has(fileKey(result)));
    ask([searchReference(), ...files.flatMap(resultReference)]);
  };

  // The preview: one item at a time, in the URL; links inside it keep an in-panel history.
  const token = params.preview;
  const target = useMemo(() => decodePreview(token), [token]);
  const preview = usePreview(target ? token : undefined);
  const { start } = preview;
  const open = useCallback(
    (next: PreviewTarget) => {
      capture('search_result_opened', { kind: next.kind });
      start(previewToken(next));
    },
    [start],
  );
  const isOpen = useCallback((candidate: PreviewTarget) => token === previewToken(candidate), [token]);
  const previewMatches = useMemo<ByteRange[] | undefined>(
    () =>
      target?.kind === 'source'
        ? page?.results.find(
            (result): result is FileResult =>
              result.kind === 'File' && result.repositoryId === target.repositoryId && result.path === target.path,
          )?.contentMatch?.ranges
        : undefined,
    [target, page],
  );

  const actions: ResultActions = {
    open,
    isOpen,
    narrow: narrowTo,
    askAboutFile: (result) => ask(resultReference(result)),
    selected,
    toggleSelected,
    repositoryName,
    provider,
    repository: repositoryDetails,
  };

  const facetSelection: FacetSelection = useMemo(
    () => ({
      repositories: selectedRepositories(tokens),
      excluded: excludedRepositories(tokens),
      owners: selectedValues(tokens, 'org'),
      language: selectedLanguage(tokens),
    }),
    [tokens],
  );
  const facetActions: FacetActions = {
    repository: (name) => submitQuery(toggleRepository(q, name)),
    exclude: (name) => submitQuery(toggleExcludedRepository(q, name)),
    owner: (owner) => submitQuery(toggleOwner(q, owner)),
    language: (language) => submitQuery(toggleLanguage(q, language)),
  };

  const submitText = (text: string) => {
    const trimmed = text.trim();
    if (trimmed === q && !params.page) {
      void results.refetch();
      if (counted) void tally.refetch();
      return;
    }
    submit({ q: trimmed || undefined });
  };
  const selectHistory = (entry: HistoryEntry) => submit({ q: entry.query });

  // `/` focuses the query; `j` and `k` move between excerpts and symbol rows. The preview closes itself on Esc.
  const content = useRef<HTMLDivElement>(null);
  useEffect(() => {
    const keydown = (event: KeyboardEvent) => {
      if (event.isComposing || event.defaultPrevented) return;
      if (editable(event.target) || event.altKey || event.ctrlKey || event.metaKey) return;
      if (event.key === '/') {
        event.preventDefault();
        editor.current?.focus();
        return;
      }
      if (event.key !== 'j' && event.key !== 'k') return;
      const matches = [...(content.current?.querySelectorAll<HTMLElement>('[data-search-match]') ?? [])];
      if (!matches.length) return;
      event.preventDefault();
      const index = matches.indexOf(document.activeElement as HTMLElement);
      const next =
        index < 0
          ? event.key === 'j'
            ? 0
            : matches.length - 1
          : Math.min(matches.length - 1, Math.max(0, index + (event.key === 'j' ? 1 : -1)));
      matches[next].focus();
      matches[next].scrollIntoView({ block: 'nearest' });
    };
    document.addEventListener('keydown', keydown);
    return () => document.removeEventListener('keydown', keydown);
  }, []);
  // The landing focuses the field.
  useEffect(() => {
    if (!q) editor.current?.focus();
  }, [q]);

  const tenantName = scope.tenant?.name;
  useEffect(() => {
    document.title = [q ? `${q} · Code search` : 'Code search', tenantName, 'Corfedo'].filter(Boolean).join(' · ');
  }, [q, tenantName]);

  // The layouts of the responsive table follow the scroll column's width, so an expanded or widened sidebar gives the
  // layout of a narrower window: 1280 px less the full sidebar, 1024 px and 768 px less the icon rail.
  const width = useParentWidth(content);
  const header = useRef<HTMLDivElement>(null);
  const facetFrame = useFacetFrame(content, header);
  const [facetColumn, facetsContinue] = useScrollsFurther();
  const xl = width >= 1024;
  const large = width >= 976;
  const facetPanel = usePanelWidth('search-filters', facetBounds);
  const facetMax = Math.max(facetBounds.min, Math.min(facetBounds.max, width - resultsMinWidth));
  const facetWidth = Math.min(facetPanel.width, facetMax);
  const tablet = width >= 720;
  const notice = q && !syntax ? pageNotice(page, restarted === requestKey && !params.page, () => void results.refetch()) : undefined;
  const coverage = useMemo(() => (page ? coverageItems(page, tokens, counts) : []), [page, tokens, counts]);
  const entries = useMemo(() => dependencyEntries(q, tokens), [q, tokens]);
  const facets =
    page &&
    (counting ? <FacetSkeleton /> : <Facets page={page} tally={counts} table={table} selection={facetSelection} actions={facetActions} />);
  const errorId = syntax ? 'search-syntax-error' : undefined;
  const resultsShown = !!q && !syntax && !results.isError;
  const firstLoad = !!request && !page && !syntax && !results.isError;
  const onTab = (next: boolean) => submitQuery(withSymbols(q, next));
  const words = symbols ? lookupWords(tokens) : [];

  const askControl = (size: 'full' | 'short' | 'icon') => (
    <span ref={askButton}>
      <AskButton selected={selected.size} size={size} onAsk={askAboutSearch} onClear={clearSelection} />
    </span>
  );
  // An empty page's heading says there are no results, so the count line is left out.
  const found = !!page?.results.length;
  const countParts = page && !syntax && (
    <>
      {found && (counting ? <CountSkeleton /> : <span className="text-foreground tabular">{countLine(page, counts, !params.page)}</span>)}
      <span className="flex items-center gap-x-2">
        {tablet && found && <span aria-hidden="true">·</span>}
        <DetailsButton page={page} query={q} pageNumber={pageNumber} others={coverage.slice(1)} entries={entries} />
        {coverage[0] && (
          <>
            <span aria-hidden="true">·</span>
            <CoverageButton item={coverage[0]} indexer={indexer} table={table} />
          </>
        )}
      </span>
    </>
  );
  const filters = !large && page && (
    <Filters count={qualifiers.length} sheet={!tablet}>
      {facets}
    </Filters>
  );
  const toolbar = (
    <div className="flex flex-wrap items-center gap-x-4 border-b">
      <ResultTabs symbols={symbols} onSelect={onTab} />
      {!tablet ? (
        <span className="ml-auto">{askControl('icon')}</span>
      ) : (
        <div
          className="ml-auto flex min-h-10 min-w-0 flex-wrap items-center justify-end gap-x-2 text-sm text-muted-foreground"
          aria-busy={stale || counting}
        >
          {firstLoad ? <CountSkeleton /> : countParts}
          {filters}
          {askControl(xl ? 'full' : 'short')}
        </div>
      )}
    </div>
  );
  const pagination = page && (
    <Pagination
      pageNumber={pageNumber}
      hasPrevious={!!params.page}
      next={page.continuation}
      onPrevious={() => (pageNumber > 1 ? router.history.back() : go({ page: undefined }))}
      onNext={(continuation) => {
        go({ page: continuation, preview: undefined }, { page: pageNumber + 1 });
        requestAnimationFrame(() => content.current?.parentElement?.scrollTo({ top: 0 }));
      }}
    />
  );
  const phoneCounts = !tablet && (
    <div className="flex items-center gap-3 pt-2 text-sm text-muted-foreground">
      <div className="grid min-w-0 flex-1 gap-0.5">{firstLoad ? <CountSkeleton /> : countParts}</div>
      {filters}
    </div>
  );

  // With a query the header spans the scroll column, so its divider reaches both edges; the progress line runs on the divider.
  const landing = !q;
  return (
    <div data-page-fill className="relative flex h-full">
      <div className="relative min-w-0 flex-1 overflow-y-auto overscroll-y-none scrollbar-thin">
        <h1 className="sr-only">Code search</h1>
        <div
          ref={header}
          className={landing ? 'px-6 pt-[clamp(2.5rem,9vh,5.5rem)] max-md:pt-6 max-sm:px-4' : 'sticky top-0 z-20 border-b bg-background'}
        >
          {/* Below 768 px the app's top bar already shows the logo. */}
          {landing && (
            <div className="mb-7 flex justify-center max-md:hidden">
              <Brand twoTone className="h-11 w-auto" />
            </div>
          )}
          <div className={cn('grid w-full gap-2', landing ? 'mx-auto max-w-[62rem]' : 'px-6 py-4 max-sm:px-4 max-sm:py-3')}>
            <QueryBar
              editor={editor}
              value={q}
              invalid={!!syntax}
              errorId={errorId}
              repositories={searchable}
              unitName={unitName}
              onSubmit={submitText}
              onAsk={(text) => ask([searchReference(text)], text)}
              onHistory={selectHistory}
            />
            {syntax && (
              <p id={errorId} role="alert" className="text-danger">
                {syntax.message}
              </p>
            )}
          </div>
          {busy && (
            <span aria-hidden="true" className="absolute inset-x-0 -bottom-px h-0.5 overflow-hidden">
              <span className="block h-full w-1/3 animate-[search-progress_1.1s_ease-in-out_infinite] bg-primary motion-reduce:hidden" />
            </span>
          )}
        </div>
        {/* The results carry the bottom padding themselves, so the facet column's row reaches the end of the scroll column. */}
        <div ref={content} className={cn('w-full px-6 max-sm:px-4', landing ? 'pt-6' : 'pt-2', !resultsShown && 'pb-12')}>
          <p className="sr-only" aria-live="polite">
            {page && !stale && !counting ? countLine(page, counts, !params.page) : ''}
          </p>
          {landing ? (
            <Landing
              examples={examples}
              onExample={(query) => editor.current?.replace(query)}
              onInsert={(text) => editor.current?.insert(text)}
            />
          ) : // A rejected symbol query keeps the result types, so Code returns to the query that ran.
          syntax ? (
            symbols && (
              <div className="border-b">
                <ResultTabs symbols onSelect={onTab} />
              </div>
            )
          ) : results.isError ? (
            <Failure error={results.error} retry={() => void results.refetch()} />
          ) : (
            // The facet column keeps the width the user gives it, whatever the results name.
            <div className="grid gap-x-8" style={large ? { gridTemplateColumns: `${facetWidth}px minmax(0,1fr)` } : undefined}>
              {/* The column fades out at the bottom while it scrolls further, so a cut-off list reads as one that continues. */}
              {large && (
                <aside style={facetFrame} aria-busy={stale || firstLoad || counting} className="sticky flex flex-col self-start">
                  <div
                    ref={facetColumn}
                    className={cn('min-h-0 overflow-y-auto pt-3 pb-3 scrollbar-thin', facetsContinue && 'mask-b-from-[calc(100%-3rem)]')}
                  >
                    {firstLoad ? (
                      <FacetSkeleton />
                    ) : (
                      <div className={cn('transition-opacity duration-150', stale && 'opacity-60')}>{facets}</div>
                    )}
                  </div>
                  <ResizeHandle
                    label="Resize filters"
                    edge="end"
                    width={facetWidth}
                    bounds={{ ...facetBounds, max: facetMax }}
                    onResize={facetPanel.setWidth}
                    onReset={facetPanel.reset}
                    className="-right-5.5"
                  />
                </aside>
              )}
              <div className="grid min-w-0 content-start gap-3 pb-12">
                {toolbar}
                {phoneCounts}
                <div
                  className={cn('grid min-w-0 content-start gap-3 transition-opacity duration-150', stale && 'opacity-60')}
                  aria-busy={stale || firstLoad}
                >
                  {notice && <Notice notice={notice} />}
                  {firstLoad ? (
                    <SkeletonRows />
                  ) : !page ? null : page // An empty page can continue, when the search stopped before its first result, and can follow other pages.
                    .results.length === 0 ? (
                    <>
                      <EmptyResults
                        page={page}
                        later={!!params.page}
                        coverage={coverage}
                        indexer={indexer}
                        hasScope={qualifiers.length > 0}
                        onClearScope={clearScope}
                        onRetry={() => void results.refetch()}
                      />
                      {pagination}
                    </>
                  ) : (
                    <>
                      {symbols && words.length > 1 && (
                        <p className="text-sm text-muted-foreground">
                          Names that contain {words.join(', ')} in any order and naming style.
                        </p>
                      )}
                      <Results page={page} actions={actions} />
                      {symbols && words.length > 1 && page.results.length < fewSymbols && (
                        <OneWord words={words} onSelect={(word) => submitQuery(withOneWord(q, word))} />
                      )}
                      {pagination}
                    </>
                  )}
                  {page && page.results.length === 0 && symbols && words.length > 1 && (
                    <OneWord words={words} onSelect={(word) => submitQuery(withOneWord(q, word))} />
                  )}
                </div>
              </div>
            </div>
          )}
        </div>
      </div>
      <PreviewHost
        preview={preview}
        render={(shown, controls) => {
          const shownTarget = decodePreview(shown);
          return (
            shownTarget && (
              <SearchPreview
                target={shownTarget}
                matches={shown === token ? previewMatches : undefined}
                onNavigate={(next) => preview.follow(previewToken(next))}
                {...controls}
                onScope={narrowTo}
                repositoryName={repositoryName}
              />
            )
          );
        }}
      />
    </div>
  );
}

/** The width of the element's parent, following resizes; the window's width until it is measured. */
function useParentWidth(element: RefObject<HTMLElement | null>) {
  const [width, setWidth] = useState(() => window.innerWidth);
  useLayoutEffect(() => {
    const parent = element.current?.parentElement;
    if (!parent) return;
    setWidth(parent.clientWidth);
    const observer = new ResizeObserver(() => setWidth(parent.clientWidth));
    observer.observe(parent);
    return () => observer.disconnect();
  }, [element]);
  return width;
}

/**
 * Where the facet column sticks: right below the query header, whose height changes as the query wraps, so it does not move when
 * the results start to scroll, and down to the bottom of the scroll column. `content` is the scroll column's content, after its
 * top padding of 0.5 rem; the results' bottom padding keeps the column's row reaching the end, so the column is not pushed up there.
 */
function useFacetFrame(content: RefObject<HTMLElement | null>, header: RefObject<HTMLElement | null>) {
  const [heights, setHeights] = useState({ header: 64, column: window.innerHeight });
  useLayoutEffect(() => {
    const column = content.current?.parentElement,
      top = header.current;
    if (!column || !top) return;
    const measure = () => setHeights({ header: top.offsetHeight, column: column.clientHeight });
    measure();
    const observer = new ResizeObserver(measure);
    observer.observe(column);
    observer.observe(top);
    return () => observer.disconnect();
  }, [content, header]);
  const top = heights.header + 8;
  return { top, maxHeight: Math.max(0, heights.column - top) };
}

/** A ref for a scroller and whether it has content below its visible part, following scrolling, resizes and changes to its content. */
function useScrollsFurther() {
  const [further, setFurther] = useState(false);
  const ref = useCallback((scroller: HTMLElement | null) => {
    if (!scroller) return;
    const measure = () => setFurther(scroller.scrollTop + scroller.clientHeight < scroller.scrollHeight - 1);
    measure();
    const resize = new ResizeObserver(measure);
    resize.observe(scroller);
    const mutation = new MutationObserver(measure);
    mutation.observe(scroller, { childList: true, subtree: true });
    scroller.addEventListener('scroll', measure, { passive: true });
    return () => {
      resize.disconnect();
      mutation.disconnect();
      scroller.removeEventListener('scroll', measure);
      setFurther(false);
    };
  }, []);
  return [ref, further] as const;
}

/** "Look up one word instead": each word as a button that runs Symbols for that word alone. */
function OneWord({ words, onSelect }: { words: string[]; onSelect: (word: string) => void }) {
  return (
    <div className="flex flex-wrap items-center gap-2 text-sm">
      <span className="text-muted-foreground">Look up one word instead</span>
      {[...new Set(words)].map((word) => (
        <Button key={word} variant="outline" size="sm" className="font-mono" onClick={() => onSelect(word)}>
          {word}
        </Button>
      ))}
    </div>
  );
}

function FacetSkeleton() {
  return (
    <div aria-hidden="true" className="grid gap-2.5 px-2">
      {[40, 70, 60, 64, 52, 48, 58].map((width, index) => (
        <div key={index} className="h-3.5 animate-pulse rounded-sm bg-muted motion-reduce:animate-none" style={{ width: `${width}%` }} />
      ))}
    </div>
  );
}

function Filters({ count, sheet, children }: { count: number; sheet: boolean; children: ReactNode }) {
  if (sheet)
    return (
      <Sheet>
        <SheetTrigger asChild>
          <FiltersButton count={count} />
        </SheetTrigger>
        <SheetContent side="left" className="w-80 gap-0 p-0">
          <SheetHeader className="border-b">
            <SheetTitle>Filters</SheetTitle>
            <SheetDescription className="sr-only">Narrow the results by repository, owner or language</SheetDescription>
          </SheetHeader>
          <div className="overflow-y-auto p-3">{children}</div>
        </SheetContent>
      </Sheet>
    );
  return (
    <Popover>
      <PopoverTrigger asChild>
        <FiltersButton count={count} />
      </PopoverTrigger>
      <PopoverContent align="end" className="max-h-[70vh] w-80 overflow-y-auto p-2">
        {children}
      </PopoverContent>
    </Popover>
  );
}

/**
 * No results: with no searchable repository in scope, why and its action ("corfedo-blog is not indexed yet, so there is nothing to
 * search."), otherwise a tip; both offer Clear scope.
 */
function EmptyResults({
  page,
  later,
  coverage,
  indexer,
  hasScope,
  onClearScope,
  onRetry,
}: {
  page: Page;
  later: boolean;
  coverage: ReturnType<typeof coverageItems>;
  indexer: boolean;
  hasScope: boolean;
  onClearScope: () => void;
  onRetry: () => void;
}) {
  const searchable = page.coverage.total - page.coverage.unavailable;
  const clear = hasScope && (
    <Button variant="outline" size="sm" onClick={onClearScope}>
      Clear scope
    </Button>
  );
  const repositories = (value: number) => `${value.toLocaleString('en-US')} ${value === 1 ? 'repository' : 'repositories'}`;
  // A search stopped at its time limit before its first result searched nothing.
  const timedOut = searchable === 0 && page.coverage.unavailable > 0 && !!page.execution?.partialReasons.includes('Deadline');
  if (searchable === 0) {
    const notIndexed = coverage.find((item) => item.kind === 'notIndexed');
    const short = (name: string) => name.slice(name.lastIndexOf('/') + 1);
    const failed = page.coverage.unavailable - (notIndexed?.count ?? 0);
    let reason: ReactNode = 'The scope matches no repositories you can search.';
    let action: ReactNode = null;
    if (timedOut) {
      reason = 'It stopped at the time limit before its first result. Try again, or narrow the search.';
      action = (
        <Button variant="outline" size="sm" onClick={onRetry}>
          Try again
        </Button>
      );
    } else if (failed > 0) {
      reason = `${repositories(failed)} could not be searched.`;
      action = (
        <Button variant="outline" size="sm" onClick={onRetry}>
          Try again
        </Button>
      );
    } else if (notIndexed) {
      const one = notIndexed.count === 1 && notIndexed.names[0];
      reason = one
        ? `${short(one)} is not indexed yet, so there is nothing to search.`
        : `${repositories(notIndexed.count)} are not indexed yet, so there is nothing to search.`;
      if (indexer)
        action =
          one && notIndexed.repositoryIds[0] ? (
            <Button asChild variant="outline" size="sm">
              <Link
                to="/repositories/$repository"
                params={{ repository: repositoryParam({ repositoryId: notIndexed.repositoryIds[0], name: one }) }}
              >
                Index {short(one)}
              </Link>
            </Button>
          ) : (
            <Button asChild variant="outline" size="sm">
              <Link to="/repositories" search={{ status: 'not-indexed' }}>
                Index them
              </Link>
            </Button>
          );
    } else if (coverage[0]) reason = coverageReason(coverage[0]);
    return (
      <div className="grid justify-items-start gap-2 py-8">
        <p className="text-base font-medium">{timedOut ? 'The search took too long' : 'No searchable repositories in this scope'}</p>
        <p className="max-w-[65ch] text-muted-foreground">{reason}</p>
        <div className="flex gap-2 pt-1">
          {action}
          {clear}
        </div>
      </div>
    );
  }
  if (page.continuation)
    return (
      <div className="grid justify-items-start gap-2 py-8">
        <p className="text-base font-medium">No results yet</p>
        <p className="max-w-[65ch] text-muted-foreground">The search stopped before it finished. Select Next to keep searching.</p>
      </div>
    );
  if (later)
    return (
      <div className="grid justify-items-start gap-2 py-8">
        <p className="text-base font-medium">No more results</p>
      </div>
    );
  return (
    <div className="grid justify-items-start gap-2 py-8">
      <p className="text-base font-medium">No results in {repositories(searchable)}</p>
      <p className="max-w-[65ch] text-muted-foreground">
        {page.resultType === 'Symbol'
          ? 'Check the spelling, or try fewer words from the names.'
          : 'Check the spelling, or try other words.'}
      </p>
      {clear && <div className="pt-1">{clear}</div>}
    </div>
  );
}

function Pagination({
  pageNumber,
  hasPrevious,
  next,
  onPrevious,
  onNext,
}: {
  pageNumber: number;
  hasPrevious: boolean;
  next?: string;
  onPrevious: () => void;
  onNext: (continuation: string) => void;
}) {
  if (!hasPrevious && !next) return null;
  return (
    <nav aria-label="Pagination" className="flex items-center justify-end gap-2 pt-2">
      {hasPrevious && (
        <Button variant="ghost" size="sm" onClick={onPrevious}>
          <ChevronLeftIcon />
          Previous
        </Button>
      )}
      <span className="text-muted-foreground tabular" aria-current="page">
        Page {pageNumber}
      </span>
      <Button variant="outline" size="sm" disabled={!next} onClick={() => next && onNext(next)}>
        Next
        <ChevronRightIcon />
      </Button>
    </nav>
  );
}
