import { Fragment, useCallback, useEffect, useRef, useState, type ReactNode, type Ref } from 'react';
import { defaultRangeExtractor, useVirtualizer } from '@tanstack/react-virtual';
import {
  keepPreviousData,
  useInfiniteQuery,
  useQuery,
  useQueryClient,
  type InfiniteData,
  type UseInfiniteQueryResult,
} from '@tanstack/react-query';
import { useNavigate, useParams, useSearch } from '@tanstack/react-router';
import {
  FolderIcon,
  GitCommitHorizontalIcon,
  HistoryIcon,
  ListTreeIcon,
  PanelLeftCloseIcon,
  PanelLeftOpenIcon,
  PanelRightCloseIcon,
  SearchIcon,
} from 'lucide-react';
import type { BrowserCodeSymbol, BrowserCodeTree, BrowserRepository } from '../../../api/generated';
import { useSecurityScope } from '../../../app/context';
import { Loading, Status } from '../../../components/Primitives';
import { LinesSkeleton } from '../../../components/corfedo/Skeletons';
import { ResizeHandle, usePanelWidth } from '../../../components/corfedo/ResizeHandle';
import { useMinWidth } from '../../../components/corfedo/PreviewAside';
import { rowGaps, usePageFrame, useScrollMargin } from '../../../components/corfedo/PageFrame';
import { Button } from '@/components/ui/button';
import { Popover, PopoverAnchor, PopoverContent } from '@/components/ui/popover';
import { Sheet, SheetContent, SheetDescription, SheetTitle } from '@/components/ui/sheet';
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip';
import { FileTypeIcon } from '@/lib/code-icons/CodeIcons';
import { cn } from '@/lib/utils';
import { repositoryValue } from '../../search/query/edit';
import { forbidden } from '../../security/data/queries';
import { QueryState } from '../../security/parts';
import { fileQuery, fileSymbolsQuery, symbolLookupQuery, treePagesQuery } from '../data/queries';
import { canonicalName, fileSize, isMarkdown, rasterType, shortCommit } from '../model';
import { NoCodeAccess } from '../parts';
import { useRepository } from '../repository/context';
import { repositoryParamOf } from '../address';
import type { CodeViewHandle, Identifier } from './CodeView';
import { FileView } from './FileView';
import { FileFinder } from './FileFinder';
import { CodeLink } from './links';
import { fileReference } from '../../../components/corfedo/Context';
import { Symbols, symbolLine } from './Symbols';
import { Tree } from './Tree';
import { extendLines, formatLines, nameOf, parentOf, parseLines, type CodeSearch } from './url';

const route = '/repositories/$repository/code/$';
const treeBounds = { initial: 256, min: 208, max: 480 };
// Side panels stay in view while the page scrolls and scroll on their own when taller than the page area (`cqh` of the shell's
// page frame). They end where the repository frame's bottom padding (1.5 rem) starts, so the end of the page does not push them up.
const sidePanel = 'sticky top-4 h-[calc(100cqh-2.5rem)]';
// The panels' sticky offset (`top-4`) in pixels.
const stickyTop = 16;

/* Keyboard shortcuts work everywhere except in text fields; the read-only code view counts as content, not a field. */
const typing = (target: EventTarget | null) =>
  target instanceof Element &&
  !target.closest('.cm-content') &&
  !!target.closest('input, textarea, select, [contenteditable="true"], [role="dialog"]');

/**
 * The code browser: the repository tree, a directory listing or one file at
 * the published build or a pinned commit, and the file's symbols. Line selection, the selected symbol and the commit live in the URL.
 */
export function CodePage() {
  const repository = useRepository();
  const scope = useSecurityScope();
  const navigate = useNavigate();
  const { repository: address, _splat } = useParams({ from: `/workspace${route}` });
  const repositoryId = repository.repositoryId;
  const search = useSearch({ from: `/workspace${route}` });
  const path = (_splat ?? '').replace(/^\/+|\/+$/g, '');
  const published = repository.publishedCommit ?? undefined;
  const revision = search.commit ?? published;
  const pinned = !!search.commit && search.commit !== published;

  const go = useCallback(
    (next: { path?: string; search: CodeSearch; replace?: boolean }) =>
      void navigate({
        to: route,
        params: { repository: address, _splat: next.path ?? path },
        search: next.search,
        replace: next.replace,
      }),
    [navigate, address, path],
  );

  const wide = useMinWidth(768),
    roomy = useMinWidth(1280);
  const { width, setWidth, reset } = usePanelWidth('code-tree', treeBounds);
  // The content last rendered for a settled path, kept on screen while the next path loads so navigation does not flash a loading line.
  const shown = useRef<ReactNode>(null);
  const [treeOpen, setTreeOpen] = useState(true);
  const [symbolsOpen, setSymbolsOpen] = useState(true);
  const [drawer, setDrawer] = useState<'tree' | 'symbols'>();
  const [finderRequest, setFinderRequest] = useState(false);
  const symbolsFilter = useRef<HTMLInputElement>(null);

  // A path the loaded tree lists as a directory goes straight to its listing; any other path is read as a file first and listed
  // when no file has that name. While the next file or listing loads, the previous one stays on screen (see `settling`).
  const client = useQueryClient();
  const knownDirectory =
    !path ||
    !!client
      .getQueryData<InfiniteData<BrowserCodeTree>>(treePagesQuery(scope, repositoryId, revision ?? '', parentOf(path)).queryKey)
      ?.pages.some((page) => page.entries.some((entry) => entry.path === path && entry.directory));
  const file = useQuery({
    ...fileQuery(scope, repositoryId, revision ?? '', path),
    enabled: !!revision && !knownDirectory,
    placeholderData: keepPreviousData,
  });
  const fileData = file.isPlaceholderData ? undefined : file.data;
  const directory = knownDirectory || fileData?.status === 'NotFound';
  const listing = useInfiniteQuery({ ...treePagesQuery(scope, repositoryId, revision ?? '', path), enabled: !!revision && directory });
  const found = fileData?.status === 'Found' ? fileData : undefined;
  const symbols = useQuery({
    ...fileSymbolsQuery(scope, repositoryId, revision ?? '', path),
    enabled: !!found,
    placeholderData: keepPreviousData,
  });
  // The panel may show the previous file's symbols until this file's arrive; selection and the definition layer use only this file's.
  const symbolList = symbols.data?.status === 'Found' ? symbols.data.symbols : [];
  const currentSymbols = symbols.isPlaceholderData ? [] : symbolList;
  // The symbols column is for source files: not for Markdown, images or files without symbols.
  const hasSymbols = !!found && !isMarkdown(path) && !rasterType(path) && !(symbols.data?.status === 'Found' && symbolList.length === 0);
  const symbol = search.symbol === undefined ? undefined : currentSymbols.find((item) => String(item.id) === search.symbol);
  const evidence = parseLines(search.lines);

  // The file scrolls to the URL's symbol or lines when it opens, and to a symbol when one is selected.
  // A reveal belongs to the file it was made for, so opening another file never scrolls to the previous file's line.
  const [reveal, setReveal] = useState<{ line: number; key: string; opened: string }>();
  const opened = found ? `${revision}:${path}` : undefined;
  useEffect(() => {
    if (!opened) return;
    const line = symbol ? symbolLine(symbol) : evidence?.start;
    if (line) setReveal({ line, key: `${opened}:${line}`, opened });
  }, [opened, symbol?.id]);

  const selectLines = (line: number, extend: boolean) =>
    go({ search: { ...search, lines: formatLines(extendLines(evidence, line, extend)) }, replace: true });
  // Selecting a symbol replaces the line selection; selecting the selected symbol again clears it.
  const selectSymbol = (item: BrowserCodeSymbol) => {
    if (search.symbol === String(item.id)) {
      go({ search: { ...search, symbol: undefined }, replace: true });
      return;
    }
    go({ search: { ...search, lines: undefined, symbol: String(item.id) }, replace: true });
    if (opened) setReveal({ line: symbolLine(item), key: `${opened}:symbol:${item.id}:${Date.now()}`, opened });
    setDrawer(undefined);
  };
  // "Ask Corfedo" asks about this file, or its selected lines.
  const ask = revision
    ? fileReference(
        canonicalName(repository.forgeOrigin, repository.name),
        path,
        evidence && [evidence.start, evidence.end],
        repositoryId,
        revision,
      )
    : undefined;
  const permalink = useCallback(() => {
    const url = new URL(window.location.href);
    url.search = '';
    if (revision) url.searchParams.set('commit', revision);
    if (search.lines) url.searchParams.set('lines', String(search.lines));
    return url.toString();
  }, [revision, search.lines]);

  const repositoryFilter = `repo:${repositoryValue(canonicalName(repository.forgeOrigin, repository.name))}`;
  const findUsages = useCallback(
    (name: string, everywhere = false) =>
      void navigate({ to: '/search', search: { q: everywhere ? name : `${name} ${repositoryFilter}` } }),
    [navigate, repositoryFilter],
  );
  const [definition, setDefinition] = useState<Identifier>();

  const code = useRef<CodeViewHandle>(null);
  // Go to file lives above the tree, so the shortcuts show the tree (panel or drawer) and focus the field.
  const findFile = () => {
    setFinderRequest(true);
    if (wide) setTreeOpen(true);
    else setDrawer('tree');
  };
  const showSymbols = () => {
    if (roomy) {
      setSymbolsOpen(true);
      requestAnimationFrame(() => symbolsFilter.current?.focus());
    } else setDrawer('symbols');
  };
  // Following a path in the tree, the listing or the breadcrumbs keeps the page where it is, except that a page scrolled into the
  // content returns to the top of the content, so the next file or directory starts at its first line and the repository header
  // stays scrolled away. Runs after the router has recorded the position of the entry being left, so Back still returns to it.
  const page = useRef<HTMLDivElement>(null);
  const { scroller } = usePageFrame();
  const keepPlace = () =>
    requestAnimationFrame(() => {
      if (!scroller || !page.current) return;
      const top = scroller.scrollTop + page.current.getBoundingClientRect().top - scroller.getBoundingClientRect().top - stickyTop;
      if (scroller.scrollTop > top) scroller.scrollTop = Math.max(0, top);
    });
  useEffect(() => {
    const keydown = (event: KeyboardEvent) => {
      // Ctrl/⌘ P is go to file, as in code editors, instead of the browser's Print on these pages.
      if ((event.ctrlKey || event.metaKey) && !event.altKey && !event.shiftKey && event.key.toLowerCase() === 'p') {
        event.preventDefault();
        findFile();
        return;
      }
      // Ctrl/⌘ F is search in file while a file shows as code: the editor renders only the visible lines, so the browser's find
      // would miss the rest. Inside the editor its own keymap has already opened the bar.
      if ((event.ctrlKey || event.metaKey) && !event.altKey && !event.shiftKey && event.key.toLowerCase() === 'f' && code.current) {
        if (!event.defaultPrevented) {
          event.preventDefault();
          code.current.openSearch();
        }
        return;
      }
      if (event.isComposing || event.defaultPrevented || event.altKey || event.ctrlKey || event.metaKey || typing(event.target)) return;
      if (event.key === 't') {
        event.preventDefault();
        findFile();
      } else if (event.key === 's' && hasSymbols) {
        event.preventDefault();
        showSymbols();
      } else if (event.key === 'y' && revision && search.commit !== revision) {
        event.preventDefault();
        go({ search: { ...search, commit: revision }, replace: true });
      }
    };
    document.addEventListener('keydown', keydown);
    return () => document.removeEventListener('keydown', keydown);
  });

  if (!revision) return <Status busy={false}>Code can be browsed once the repository is indexed.</Status>;
  const files = (
    <div className="flex min-h-0 flex-1 flex-col gap-2">
      <FileFinder
        repositoryId={repositoryId}
        pinned={pinned}
        focusRequest={finderRequest}
        onFocusHandled={() => setFinderRequest(false)}
        onSelect={(target) => {
          setDrawer(undefined);
          go({ path: target, search: { commit: search.commit } });
        }}
      />
      <Tree
        repositoryId={repositoryId}
        address={address}
        revision={revision}
        commit={search.commit}
        current={path}
        onOpen={() => setDrawer(undefined)}
        onFollow={keepPlace}
      />
    </div>
  );
  const fileError = file.isError ? file.error : listing.isError ? listing.error : undefined;
  const settling = !fileError && (directory ? listing.isPending : !fileData);
  const content = fileError ? (
    forbidden(fileError) ? (
      <NoCodeAccess />
    ) : (
      <QueryState query={file.isError ? file : listing} loading="" />
    )
  ) : settling ? (
    <Loading skeleton={!directory && <LinesSkeleton lines={24} code className="rounded-lg border p-4" />}>
      Loading {path ? nameOf(path) : 'files'}…
    </Loading>
  ) : fileData?.status === 'Stale' || listing.data?.pages[0].status === 'Stale' ? (
    <Unavailable address={address} path={path} lines={search.lines} />
  ) : fileData?.status === 'Unavailable' || listing.data?.pages[0].status === 'Unavailable' ? (
    <Status busy={false}>This code cannot be read right now. Try again shortly.</Status>
  ) : found ? (
    <div className="flex items-start gap-4">
      <FileView
        repository={repository}
        revision={revision}
        commit={search.commit}
        path={path}
        file={found}
        evidence={evidence}
        definition={symbol ? { start: symbolLine(symbol), end: Number(symbol.lines.end) } : undefined}
        reveal={reveal?.opened === opened ? reveal : undefined}
        onLines={selectLines}
        onDefinition={setDefinition}
        onUsages={(name) => findUsages(name)}
        codeHandle={code}
        onSearchInFile={() => code.current?.toggleSearch()}
        onSymbols={hasSymbols && !(roomy && symbolsOpen) ? showSymbols : undefined}
        permalink={permalink}
        ask={ask}
      />
      {roomy && hasSymbols && symbolsOpen && (
        <aside aria-label="Symbols" className={cn('flex w-64 shrink-0 flex-col gap-2', sidePanel)}>
          <div className="-mt-1.5 -mb-1 flex items-center justify-between">
            <h2 className="text-xs text-muted-foreground">Symbols</h2>
            <Tooltip>
              <TooltipTrigger asChild>
                <Button
                  type="button"
                  variant="ghost"
                  size="icon-sm"
                  aria-label="Hide symbols"
                  onClick={() => setSymbolsOpen(false)}
                  className="text-muted-foreground"
                >
                  <PanelRightCloseIcon aria-hidden="true" />
                </Button>
              </TooltipTrigger>
              <TooltipContent>Hide symbols</TooltipContent>
            </Tooltip>
          </div>
          <SymbolsPanel query={symbols} symbols={symbolList} selected={symbol} onSelect={selectSymbol} filterRef={symbolsFilter} />
        </aside>
      )}
    </div>
  ) : listing.isPending ? (
    <Loading>Loading files…</Loading>
  ) : (
    <DirectoryListing repository={repository} commit={search.commit} path={path} pages={listing} onFollow={keepPlace} />
  );
  if (!settling) shown.current = content;

  // The page area scrolls the file; the tree and symbols stick to its top and scroll on their own when taller than it.
  return (
    <div ref={page} className="flex items-start gap-4">
      {wide && treeOpen && (
        <aside aria-label="Repository files" style={{ width }} className={cn('relative flex shrink-0 flex-col', sidePanel)}>
          {files}
          {/* The handle sits in the middle of the gap to the file, clear of Go to file and the tree. */}
          <ResizeHandle
            label="Resize files panel"
            edge="end"
            width={width}
            bounds={treeBounds}
            onResize={setWidth}
            onReset={reset}
            className="-right-3.5"
          />
        </aside>
      )}
      <div className="flex min-w-0 flex-1 flex-col gap-3">
        <div className="flex min-h-8 flex-wrap items-center gap-x-3 gap-y-1">
          <Tooltip>
            <TooltipTrigger asChild>
              <Button
                type="button"
                variant="ghost"
                size="icon-sm"
                aria-label={wide ? (treeOpen ? 'Hide files' : 'Show files') : 'Files'}
                aria-expanded={wide ? treeOpen : drawer === 'tree'}
                onClick={() => (wide ? setTreeOpen((open) => !open) : setDrawer('tree'))}
                className="-ml-1 text-muted-foreground"
              >
                {wide && treeOpen ? <PanelLeftCloseIcon aria-hidden="true" /> : <PanelLeftOpenIcon aria-hidden="true" />}
              </Button>
            </TooltipTrigger>
            <TooltipContent>{wide ? (treeOpen ? 'Hide files' : 'Show files') : 'Files'}</TooltipContent>
          </Tooltip>
          <Breadcrumbs repository={repository} path={path} commit={search.commit} onFollow={keepPlace} />
          <span className="ml-auto inline-flex shrink-0 items-center gap-1.5 text-xs text-muted-foreground">
            <GitCommitHorizontalIcon className="size-4" aria-hidden="true" />
            <span className="sr-only">Commit </span>
            <span className="font-mono text-code text-foreground">{shortCommit(revision)}</span>
            {!pinned && 'indexed'}
          </span>
          <Tooltip>
            <TooltipTrigger asChild>
              <Button
                type="button"
                variant="ghost"
                size="icon-sm"
                aria-label="Go to file"
                aria-keyshortcuts="t Control+P Meta+P"
                onClick={findFile}
                className="text-muted-foreground"
              >
                <SearchIcon aria-hidden="true" />
              </Button>
            </TooltipTrigger>
            <TooltipContent>
              Go to file <kbd className="ml-2 rounded-xs border px-1 font-mono text-xs">t</kbd>
              <kbd className="ml-1 rounded-xs border px-1 font-mono text-xs">Ctrl P</kbd>
            </TooltipContent>
          </Tooltip>
        </div>
        {pinned && (
          <p role="status" className="flex flex-wrap items-center gap-x-2 gap-y-1 rounded-lg border bg-info-container/40 px-3 py-2 text-sm">
            <HistoryIcon className="size-4 shrink-0 text-info" aria-hidden="true" />
            <span>
              Viewing commit <span className="font-mono text-code">{shortCommit(search.commit!)}</span>, not the indexed commit.
            </span>
            <CodeLink repository={address} path={path} className="font-medium link">
              Open current
            </CodeLink>
          </p>
        )}
        <div
          aria-busy={settling || undefined}
          className="min-w-0 transition-opacity duration-150 ease-out aria-busy:opacity-60 aria-busy:delay-300"
        >
          {settling && shown.current ? shown.current : content}
        </div>
      </div>

      {!wide && (
        <Sheet open={drawer === 'tree'} onOpenChange={(open) => setDrawer(open ? 'tree' : undefined)}>
          <SheetContent
            side="left"
            className="w-[min(22rem,88vw)] gap-3 p-4"
            onOpenAutoFocus={(event) => {
              // Opening the drawer focuses the drawer itself, unless go to file already holds focus.
              event.preventDefault();
              const drawer = event.currentTarget as HTMLElement;
              if (!drawer.contains(document.activeElement)) drawer.focus();
            }}
          >
            <SheetTitle>Files</SheetTitle>
            <SheetDescription className="sr-only">Files in this repository</SheetDescription>
            {files}
          </SheetContent>
        </Sheet>
      )}
      {!roomy && found && (
        <Sheet open={drawer === 'symbols'} onOpenChange={(open) => setDrawer(open ? 'symbols' : undefined)}>
          <SheetContent side="right" className="w-[min(22rem,88vw)] gap-3 p-4">
            <SheetTitle>Symbols</SheetTitle>
            <SheetDescription className="sr-only">Symbols defined in {nameOf(path)}</SheetDescription>
            <SymbolsPanel query={symbols} symbols={symbolList} selected={symbol} onSelect={selectSymbol} />
          </SheetContent>
        </Sheet>
      )}
      {definition && (
        <Definitions
          identifier={definition}
          repositoryId={repositoryId}
          pinned={pinned}
          onClose={() => setDefinition(undefined)}
          onOpen={(target, id) => {
            setDefinition(undefined);
            go({ path: target, search: { commit: pinned ? undefined : search.commit, symbol: id } });
          }}
          onUsages={(everywhere) => {
            setDefinition(undefined);
            findUsages(definition.name, everywhere);
          }}
        />
      )}
    </div>
  );
}

function SymbolsPanel({
  query,
  symbols,
  selected,
  onSelect,
  filterRef,
}: {
  query: {
    isPending: boolean;
    isError: boolean;
    error: unknown;
    refetch: () => unknown;
    data?: { status: string; continuation?: string | null };
  };
  symbols: readonly BrowserCodeSymbol[];
  selected?: BrowserCodeSymbol;
  onSelect: (symbol: BrowserCodeSymbol) => void;
  filterRef?: Ref<HTMLInputElement>;
}) {
  if (query.isPending || query.isError) return <QueryState query={query} loading="Loading symbols…" />;
  if (query.data?.status !== 'Found') return <Status busy={false}>Symbols are not available for this file.</Status>;
  return (
    <Symbols
      symbols={symbols}
      selected={selected ? String(selected.id) : undefined}
      onSelect={onSelect}
      filterRef={filterRef}
      truncated={!!query.data.continuation}
    />
  );
}

/** The path from the repository root, each directory a link; following one keeps the page in place and calls `onFollow`. */
function Breadcrumbs({
  repository,
  path,
  commit,
  onFollow,
}: {
  repository: BrowserRepository;
  path: string;
  commit?: string;
  onFollow: () => void;
}) {
  const segments = path ? path.split('/') : [];
  const root = repository.name.slice(repository.name.lastIndexOf('/') + 1);
  return (
    <nav aria-label="Path" className="min-w-0 flex-1 font-mono text-code max-md:order-last max-md:basis-full">
      <ol className="flex flex-wrap items-center gap-x-1">
        <li>
          <CodeLink
            repository={repositoryParamOf(repository)}
            path=""
            commit={commit}
            aria-current={segments.length ? undefined : 'page'}
            className={segments.length ? 'link' : 'font-medium hover:underline'}
            resetScroll={false}
            onClick={onFollow}
          >
            {root}
          </CodeLink>
        </li>
        {segments.map((segment, index) => {
          const last = index === segments.length - 1;
          return (
            <Fragment key={index}>
              <li aria-hidden="true" className="text-muted-foreground">
                /
              </li>
              <li className="min-w-0 break-all">
                {last ? (
                  <span aria-current="page" className="font-medium">
                    {segment}
                  </span>
                ) : (
                  <CodeLink
                    repository={repositoryParamOf(repository)}
                    path={segments.slice(0, index + 1).join('/')}
                    commit={commit}
                    className="link"
                    resetScroll={false}
                    onClick={onFollow}
                  >
                    {segment}
                  </CodeLink>
                )}
              </li>
            </Fragment>
          );
        })}
      </ol>
    </nav>
  );
}

type Listing = UseInfiniteQueryResult<InfiniteData<BrowserCodeTree>>;

/** One line of a directory listing: the parent directory, an entry, or the state of the next page. */
type ListingRow =
  | { kind: 'parent'; key: string }
  | { kind: 'entry'; key: string; entry: BrowserCodeTree['entries'][number] }
  | { kind: 'more' | 'failedMore'; key: string };

/**
 * A directory's entries in the server's order, subdirectories first; an empty listing for a path means nothing exists there in this
 * build. Only the rows in view of the page scroll render, and the next page loads once the row after the loaded entries renders.
 * Following an entry keeps the page in place and calls `onFollow`.
 */
function DirectoryListing({
  repository,
  commit,
  path,
  pages,
  onFollow,
}: {
  repository: BrowserRepository;
  commit?: string;
  path: string;
  pages: Listing;
  onFollow: () => void;
}) {
  const entries = pages.data?.pages.flatMap((page) => page.entries) ?? [];
  const rows: ListingRow[] = [
    ...(path ? [{ kind: 'parent' as const, key: '..' }] : []),
    ...entries.map((entry) => ({ kind: 'entry' as const, key: entry.path, entry })),
    ...(pages.isFetchNextPageError
      ? [{ kind: 'failedMore' as const, key: 'failed-more' }]
      : pages.hasNextPage
        ? [{ kind: 'more' as const, key: 'more' }]
        : []),
  ];
  const [coarse] = useState(() => typeof window !== 'undefined' && window.matchMedia?.('(pointer: coarse)').matches);
  const { scroller, ref: list, margin } = useScrollMargin<HTMLUListElement>();
  // The focused row always renders, so focus survives scrolling it out of view.
  const [focused, setFocused] = useState<string>();
  const focusedRow = focused === undefined ? -1 : rows.findIndex((row) => row.key === focused);
  const virtual = useVirtualizer({
    count: rows.length,
    getScrollElement: () => scroller,
    estimateSize: () => (coarse ? 45 : 37),
    overscan: 12,
    scrollMargin: margin,
    getItemKey: (index) => rows[index].key,
    rangeExtractor: (range) => {
      const indexes = defaultRangeExtractor(range);
      return focusedRow < 0 || indexes.includes(focusedRow) ? indexes : [...indexes, focusedRow].sort((a, b) => a - b);
    },
  });
  const items = virtual.getVirtualItems();
  const gaps = rowGaps(items, margin, virtual.getTotalSize());
  const waiting = items.some((item) => rows[item.index]?.kind === 'more');
  const { fetchNextPage, isFetchingNextPage } = pages;
  useEffect(() => {
    if (waiting && !isFetchingNextPage) void fetchNextPage();
  }, [waiting, isFetchingNextPage, fetchNextPage, entries.length]);
  if (!entries.length)
    return path ? (
      <div className="grid justify-items-start gap-2 py-3 text-muted-foreground">
        <p>No file or directory named “{path}” in this commit.</p>
        <CodeLink repository={repositoryParamOf(repository)} path="" commit={commit} className="link">
          Browse the repository root
        </CodeLink>
      </div>
    ) : (
      <Status busy={false}>This commit has no files.</Status>
    );
  const line = 'flex h-9 items-center gap-2 px-3 pointer-coarse:h-11';
  return (
    <ul
      ref={list}
      aria-label={path ? `Contents of ${path}` : 'Repository root'}
      className="surface-group overflow-hidden [overflow-anchor:none]"
      onFocus={(event) => setFocused((event.target as HTMLElement).closest<HTMLElement>('[data-row]')?.dataset.row)}
    >
      {items.map((item, position) => {
        const row = rows[item.index];
        return (
          <Fragment key={row.key}>
            {gaps.before[position] > 0 && <li aria-hidden="true" style={{ height: gaps.before[position] }} />}
            <li
              data-row={row.key}
              data-index={item.index}
              ref={virtual.measureElement}
              className={cn(item.index > 0 && 'border-t border-hairline')}
            >
              {row.kind === 'parent' ? (
                <CodeLink
                  repository={repositoryParamOf(repository)}
                  path={parentOf(path)}
                  commit={commit}
                  className={cn(line, 'font-mono text-code text-muted-foreground hover:bg-accent focus-visible:-outline-offset-2')}
                  resetScroll={false}
                  onClick={onFollow}
                >
                  <FolderIcon className="size-4" aria-hidden="true" />
                  ..<span className="sr-only">Parent directory</span>
                </CodeLink>
              ) : row.kind === 'entry' ? (
                <CodeLink
                  repository={repositoryParamOf(repository)}
                  path={row.entry.path}
                  commit={commit}
                  className={cn(line, 'hover:bg-accent focus-visible:-outline-offset-2')}
                  resetScroll={false}
                  onClick={onFollow}
                >
                  <FileTypeIcon path={row.entry.path} directory={row.entry.directory} />
                  <span className="min-w-0 flex-1 truncate font-mono text-code">{nameOf(row.entry.path)}</span>
                  {!row.entry.directory && (
                    <span className="text-xs text-muted-foreground tabular">{fileSize(Number(row.entry.sizeBytes))}</span>
                  )}
                </CodeLink>
              ) : row.kind === 'failedMore' ? (
                <p className={cn(line, 'text-danger')}>
                  The next entries could not be loaded.
                  <button type="button" className="link" onClick={() => void fetchNextPage()}>
                    Retry
                  </button>
                </p>
              ) : (
                <p className={cn(line, 'text-muted-foreground')} role="status">
                  Loading more…
                </p>
              )}
            </li>
          </Fragment>
        );
      })}
      {gaps.after > 0 && <li aria-hidden="true" style={{ height: gaps.after }} />}
    </ul>
  );
}

/** A pinned commit that is no longer retained. */
function Unavailable({ address, path, lines }: { address: string; path: string; lines?: string }) {
  return (
    <div className="grid justify-items-start gap-2 py-3">
      <p>This revision is no longer available.</p>
      <p className="text-sm text-muted-foreground">The current version may differ, including its line numbers.</p>
      <CodeLink repository={address} path={path} search={{ lines }} className="text-sm font-medium link">
        Open current version
      </CodeLink>
    </div>
  );
}

/**
 * Go to definition: an exact-name lookup in the repository's published build. One match opens it; several show a picker; none
 * says so. Find usages searches the name in this repository or everywhere.
 */
function Definitions({
  identifier,
  repositoryId,
  pinned,
  onClose,
  onOpen,
  onUsages,
}: {
  identifier: Identifier;
  repositoryId: string;
  pinned: boolean;
  onClose: () => void;
  onOpen: (path: string, symbol: string) => void;
  onUsages: (everywhere: boolean) => void;
}) {
  const scope = useSecurityScope();
  const lookup = useQuery(symbolLookupQuery(scope, repositoryId, identifier.name));
  const matches = (lookup.data?.matches ?? []).filter((match) => match.path && match.symbol && match.status === 'Found');
  const single = lookup.data && lookup.data.status !== 'Unavailable' && matches.length === 1 ? matches[0] : undefined;
  useEffect(() => {
    if (single) onOpen(single.path!, String(single.symbol!.id));
  }, [single]);
  // Focus moves to the first definition once the lookup returns, so the picker works from the keyboard after F12.
  const list = useRef<HTMLUListElement>(null);
  useEffect(() => {
    list.current?.querySelector('button')?.focus();
  }, [matches.length]);
  if (single) return null;
  const anchor = { left: identifier.rect.left, top: identifier.rect.bottom };
  return (
    <Popover
      open
      onOpenChange={(open) => {
        if (!open) onClose();
      }}
    >
      <PopoverAnchor asChild>
        <span aria-hidden="true" style={{ position: 'fixed', left: anchor.left, top: anchor.top, width: 1, height: 1 }} />
      </PopoverAnchor>
      <PopoverContent
        align="start"
        onOpenAutoFocus={(event) => event.preventDefault()}
        className="w-[min(32rem,calc(100vw-2rem))] gap-2 p-2"
      >
        <p className="px-2 pt-1 text-xs text-muted-foreground">
          Definitions of <span className="font-mono text-code text-foreground">{identifier.name}</span>
          {pinned && ' in the indexed commit'}
        </p>
        {lookup.isPending ? (
          <Loading className="px-2">Looking up definitions…</Loading>
        ) : lookup.isError ? (
          <div className="px-2">
            <QueryState query={lookup} loading="" />
          </div>
        ) : lookup.data.status === 'Unavailable' ? (
          <p className="px-2 text-sm text-muted-foreground">Definitions cannot be looked up right now.</p>
        ) : matches.length === 0 ? (
          <p className="px-2 text-sm">No definition found in this repository.</p>
        ) : (
          <>
            <ul ref={list} aria-label="Definitions" className="max-h-72 overflow-y-auto scrollbar-thin">
              {matches.map((match) => (
                <li key={`${match.path}:${match.symbol!.id}`}>
                  <button
                    type="button"
                    onClick={() => onOpen(match.path!, String(match.symbol!.id))}
                    className="grid w-full gap-0.5 rounded-md px-2 py-1.5 text-left hover:bg-accent focus-visible:-outline-offset-2"
                  >
                    <span className="flex min-w-0 items-center gap-2 font-mono text-code">
                      <span className="truncate">{match.path}</span>
                      <span className="shrink-0 text-muted-foreground tabular">:{Number(match.symbol!.lines.start)}</span>
                    </span>
                    <span className="text-xs text-muted-foreground">{match.symbol!.kind}</span>
                  </button>
                </li>
              ))}
            </ul>
            <p className="px-2 text-xs text-muted-foreground">
              Matched by name in the index, so some may be unrelated.
              {lookup.data.hasMore && ' Showing the first matches.'}
            </p>
          </>
        )}
        <div className="flex flex-wrap gap-1 border-t pt-2">
          <Button type="button" variant="ghost" size="sm" onClick={() => onUsages(false)}>
            Find usages<Kbd>Shift F12</Kbd>
          </Button>
          <Button type="button" variant="ghost" size="sm" onClick={() => onUsages(true)}>
            Search all repositories
          </Button>
        </div>
      </PopoverContent>
    </Popover>
  );
}

const Kbd = ({ children }: { children: ReactNode }) => (
  <kbd className="ml-1 rounded-xs border px-1 font-mono text-xs text-muted-foreground">{children}</kbd>
);
