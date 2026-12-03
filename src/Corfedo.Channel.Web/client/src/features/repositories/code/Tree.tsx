import { useCallback, useEffect, useLayoutEffect, useRef, useState, type KeyboardEvent } from 'react';
import { useInfiniteQuery, type InfiniteData } from '@tanstack/react-query';
import { defaultRangeExtractor, useVirtualizer } from '@tanstack/react-virtual';
import { ChevronRightIcon } from 'lucide-react';
import { FileTypeIcon } from '@/lib/code-icons/CodeIcons';
import type { BrowserCodeTree, BrowserCodeTreeEntry } from '../../../api/generated';
import { useSecurityScope } from '../../../app/context';
import { cn } from '@/lib/utils';
import { treePagesQuery } from '../data/queries';
import { CodeLink } from './links';
import { ancestorsOf, nameOf, parentOf } from './url';

type Context = {
  repositoryId: string;
  address: string;
  revision: string;
  commit?: string;
  current: string;
  onOpen?: () => void;
  onFollow?: () => void;
};

const row =
  'flex h-8 w-full min-w-0 items-center gap-1.5 rounded-md pr-2 text-left font-mono text-code text-foreground transition-colors ' +
  'duration-150 ease-out hover:bg-accent focus-visible:-outline-offset-2 pointer-coarse:h-10';
const selected =
  'relative bg-selected before:absolute before:inset-y-1 before:left-0 before:w-0.5 before:rounded-full before:bg-primary-accent hover:bg-selected';

/** What the tree knows of one directory: its loaded pages in the server's order (subdirectories, then files), and how loading stands. */
export type DirectoryState = { pages?: BrowserCodeTree[]; failed: boolean; more: boolean; failedMore: boolean };

/** One rendered line of the tree: an entry, or the state of a directory's next rows (loading, failed, empty). */
export type TreeRow =
  | { kind: 'entry'; key: string; entry: BrowserCodeTreeEntry; depth: number; open: boolean }
  | { kind: 'loading' | 'failed' | 'more' | 'failedMore' | 'empty'; key: string; directory: string; depth: number };

/**
 * The visible rows: each loaded directory's entries in the server's order, the entries of expanded directories below them, and after a
 * directory's loaded entries a row for what it still has to load. The server's order never changes as pages arrive, so loading a page
 * only adds rows after the directory's loaded ones.
 */
export function treeRows(directories: ReadonlyMap<string, DirectoryState>, expanded: ReadonlySet<string>): TreeRow[] {
  const rows: TreeRow[] = [];
  const walk = (directory: string, depth: number) => {
    const state = directories.get(directory);
    const status = (kind: Exclude<TreeRow['kind'], 'entry'>) => rows.push({ kind, key: `${kind}:${directory}`, directory, depth });
    if (!state?.pages) {
      status(state?.failed ? 'failed' : 'loading');
      return;
    }
    if (state.pages[0]?.status !== 'Found') {
      status('failed');
      return;
    }
    const entries = state.pages.flatMap((page) => page.entries);
    for (const entry of entries) {
      const open = entry.directory && expanded.has(entry.path);
      rows.push({ kind: 'entry', key: entry.path, entry, depth, open });
      if (open) walk(entry.path, depth + 1);
    }
    if (state.failedMore) status('failedMore');
    else if (state.more) status('more');
    else if (entries.length === 0 && depth === 0) status('empty');
  };
  walk('', 0);
  return rows;
}

/**
 * The directories whose pages the tree reads: the root, the open path's ancestors, and every expanded directory that its loaded parent
 * lists and whose ancestors are all expanded.
 */
function openDirectories(expanded: ReadonlySet<string>, directories: ReadonlyMap<string, DirectoryState>, current: string) {
  const ancestors = new Set(ancestorsOf(current));
  const listed = (path: string) =>
    !!directories.get(parentOf(path))?.pages?.some((page) => page.entries.some((entry) => entry.directory && entry.path === path));
  return [
    '',
    ...[...expanded].filter(
      (path) => path && ancestorsOf(path).every((ancestor) => !ancestor || expanded.has(ancestor)) && (ancestors.has(path) || listed(path)),
    ),
  ];
}

/**
 * The repository tree at a revision: only the rows in view render, and a directory's next page loads as its last loaded rows scroll into
 * view. The ancestors of the open path start expanded, the open entry's directory loads until it lists the entry, and the entry scrolls
 * into view within the tree (never the page). Up and Down move between entries, Home and End to the first and last, Right expands a
 * directory or enters it, Left collapses it or moves to its parent, and Enter opens the entry. Following an entry keeps the page where it
 * is and calls `onFollow`, so the tree does not move under the pointer; `onOpen` is called when the entry is a file.
 */
export function Tree({ repositoryId, address, revision, commit, current, onOpen, onFollow }: Context) {
  const [expanded, setExpanded] = useState<ReadonlySet<string>>(() => new Set(ancestorsOf(current)));
  useEffect(
    () =>
      setExpanded((previous) => {
        const missing = [...ancestorsOf(current), current].filter((path) => path && !previous.has(path));
        return missing.length ? new Set([...previous, ...missing]) : previous;
      }),
    [current],
  );
  const toggle = useCallback(
    (path: string, open?: boolean) =>
      setExpanded((previous) => {
        if (open === previous.has(path)) return previous;
        const next = new Set(previous);
        if (!next.delete(path)) next.add(path);
        return next;
      }),
    [],
  );

  const [directories, setDirectories] = useState<ReadonlyMap<string, DirectoryState & { next?: () => void; retry?: () => void }>>(
    new Map(),
  );
  const report = useCallback(
    (directory: string, state?: DirectoryState & { next?: () => void; retry?: () => void }) =>
      setDirectories((previous) => {
        const next = new Map(previous);
        if (state) next.set(directory, state);
        else next.delete(directory);
        return next;
      }),
    [],
  );
  const open = openDirectories(expanded, directories, current);
  const rows = treeRows(directories, expanded);

  const list = useRef<HTMLDivElement>(null);
  const [coarse] = useState(() => typeof window !== 'undefined' && window.matchMedia?.('(pointer: coarse)').matches);
  // The focused entry always renders, so focus survives rows loading above it or scrolling it out of view.
  const [focused, setFocused] = useState<string>();
  const focusedRow = focused === undefined ? -1 : rows.findIndex((item) => item.kind === 'entry' && item.entry.path === focused);
  const virtual = useVirtualizer({
    count: rows.length,
    getScrollElement: () => list.current,
    estimateSize: () => (coarse ? 40 : 32),
    overscan: 12,
    getItemKey: (index) => rows[index].key,
    rangeExtractor: (range) => {
      const indexes = defaultRangeExtractor(range);
      return focusedRow < 0 || indexes.includes(focusedRow) ? indexes : [...indexes, focusedRow].sort((a, b) => a - b);
    },
  });
  const items = virtual.getVirtualItems();
  // Rows loading above the focused entry move it; while focus is in the tree, the tree follows it.
  const followed = useRef(focusedRow);
  useLayoutEffect(() => {
    if (focusedRow >= 0 && followed.current >= 0 && focusedRow !== followed.current && list.current?.contains(document.activeElement))
      virtual.scrollToIndex(focusedRow, { align: 'auto' });
    followed.current = focusedRow;
  }, [focusedRow]);

  // A directory's next page loads once the row after its loaded entries is rendered.
  const waiting = items.map((item) => rows[item.index]).flatMap((item) => (item?.kind === 'more' ? [item.directory] : []));
  const loadedPages = waiting.map((directory) => `${directory}\n${directories.get(directory)?.pages?.length ?? 0}`).join('\n');
  useEffect(() => {
    for (const directory of waiting) directories.get(directory)?.next?.();
  }, [loadedPages]);

  // The open entry's directory loads until it lists the entry; then the entry scrolls into view once.
  const index = rows.findIndex((item) => item.kind === 'entry' && item.entry.path === current);
  const parent = current ? parentOf(current) : undefined;
  const parentState = parent === undefined ? undefined : directories.get(parent);
  useEffect(() => {
    if (index < 0 && parentState?.more && !parentState.failedMore) parentState.next?.();
  }, [index, parentState]);
  const revealed = useRef<string>(undefined);
  useLayoutEffect(() => {
    if (index < 0 || revealed.current === current) return;
    revealed.current = current;
    virtual.scrollToIndex(index, { align: 'auto' });
  }, [index, current]);

  // One tab stop: the focused entry, else the open one, else the first.
  const focusIndex = Math.max(
    0,
    rows.findIndex((item) => item.kind === 'entry' && item.entry.path === (focused ?? current)),
  );
  const tabStop = rows.findIndex((item, at) => item.kind === 'entry' && at >= focusIndex);
  const pending = useRef<string>(undefined);
  const focusEntry = (target: number) => {
    const item = rows[target];
    if (item?.kind !== 'entry') return;
    setFocused(item.entry.path);
    pending.current = item.entry.path;
    virtual.scrollToIndex(target, { align: 'auto' });
  };
  useEffect(() => {
    if (!pending.current) return;
    const link = list.current?.querySelector<HTMLElement>(`[data-path="${CSS.escape(pending.current)}"] a`);
    if (link) {
      link.focus();
      pending.current = undefined;
    }
  });
  const keyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    const at = Number((event.target as HTMLElement).closest<HTMLElement>('[data-index]')?.dataset.index ?? -1);
    const item = rows[at];
    if (item?.kind !== 'entry') return;
    const entries = rows.map((other, position) => (other.kind === 'entry' ? position : -1)).filter((position) => position >= 0);
    const step = (direction: 1 | -1) => entries[entries.indexOf(at) + direction];
    const handled = () => event.preventDefault();
    if (event.key === 'ArrowDown') {
      handled();
      focusEntry(step(1));
    } else if (event.key === 'ArrowUp') {
      handled();
      focusEntry(step(-1));
    } else if (event.key === 'Home') {
      handled();
      focusEntry(entries[0]);
    } else if (event.key === 'End') {
      handled();
      focusEntry(entries.at(-1)!);
    } else if (event.key === 'ArrowRight' && item.entry.directory) {
      handled();
      if (!item.open) toggle(item.entry.path, true);
      else if (rows[at + 1]?.depth === item.depth + 1) focusEntry(at + 1);
    } else if (event.key === 'ArrowLeft') {
      handled();
      if (item.open) toggle(item.entry.path, false);
      else focusEntry(rows.findLastIndex((other, position) => position < at && other.kind === 'entry' && other.depth === item.depth - 1));
    }
  };

  const context = { address, commit, current, onOpen, onFollow };
  return (
    <nav aria-label="Files" className="flex min-h-0 flex-1 flex-col">
      {open.map((directory) => (
        <DirectoryPages key={directory} repositoryId={repositoryId} revision={revision} directory={directory} report={report} />
      ))}
      <div ref={list} className="-mx-1 min-h-0 flex-1 overflow-y-auto px-1 pb-2 scrollbar-thin [overflow-anchor:none]">
        <div
          role="tree"
          aria-label="Repository files"
          onKeyDown={keyDown}
          className="relative w-full"
          style={{ height: virtual.getTotalSize() }}
        >
          {items.map((item) => {
            const line = rows[item.index];
            return (
              <div
                key={item.key}
                data-index={item.index}
                ref={virtual.measureElement}
                className="absolute top-0 left-0 w-full"
                style={{ transform: `translateY(${item.start}px)` }}
                {...(line.kind === 'entry' ? { 'data-path': line.entry.path } : {})}
                role={line.kind === 'entry' ? 'treeitem' : 'none'}
                aria-level={line.kind === 'entry' ? line.depth + 1 : undefined}
                aria-expanded={line.kind === 'entry' && line.entry.directory ? line.open : undefined}
                aria-selected={line.kind === 'entry' ? line.entry.path === current : undefined}
              >
                {line.kind === 'entry' ? (
                  <Entry
                    line={line}
                    context={context}
                    tabbable={item.index === tabStop}
                    toggle={toggle}
                    onFocus={() => setFocused(line.entry.path)}
                  />
                ) : (
                  <Status line={line} directory={directories.get(line.directory)} />
                )}
              </div>
            );
          })}
        </div>
      </div>
    </nav>
  );
}

const indent = (depth: number) => ({ paddingLeft: `${depth * 0.75 + 0.25}rem` });

function Entry({
  line,
  context,
  tabbable,
  toggle,
  onFocus,
}: {
  line: Extract<TreeRow, { kind: 'entry' }>;
  context: Omit<Context, 'repositoryId' | 'revision'>;
  tabbable: boolean;
  toggle: (path: string, open?: boolean) => void;
  onFocus: () => void;
}) {
  const { entry, open } = line;
  const active = entry.path === context.current;
  return (
    <div className={cn(row, active && selected)} style={indent(line.depth)}>
      {entry.directory ? (
        <button
          type="button"
          tabIndex={-1}
          aria-label={open ? `Collapse ${nameOf(entry.path)}` : `Expand ${nameOf(entry.path)}`}
          onClick={() => toggle(entry.path)}
          className="grid size-5 shrink-0 place-items-center rounded-xs text-muted-foreground hover:text-foreground"
        >
          <ChevronRightIcon className={cn('size-3.5 transition-transform duration-150 ease-out', open && 'rotate-90')} aria-hidden="true" />
        </button>
      ) : (
        <span className="size-5 shrink-0" />
      )}
      <CodeLink
        repository={context.address}
        path={entry.path}
        commit={context.commit}
        aria-current={active ? 'page' : undefined}
        tabIndex={tabbable ? 0 : -1}
        title={entry.path}
        className="flex min-w-0 flex-1 items-center gap-1.5 self-stretch focus-visible:outline-none"
        resetScroll={false}
        onFocus={onFocus}
        onClick={() => {
          if (entry.directory && !open) toggle(entry.path, true);
          if (!entry.directory) context.onOpen?.();
          context.onFollow?.();
        }}
      >
        <FileTypeIcon path={entry.path} directory={entry.directory} open={open} />
        <span className="truncate">{nameOf(entry.path)}</span>
      </CodeLink>
    </div>
  );
}

function Status({ line, directory }: { line: Exclude<TreeRow, { kind: 'entry' }>; directory?: { next?: () => void; retry?: () => void } }) {
  const text = 'flex h-8 items-center text-xs text-muted-foreground pointer-coarse:h-10';
  if (line.kind === 'empty') return <p className={cn(text, 'text-sm')}>This commit has no files.</p>;
  if (line.kind === 'failed' || line.kind === 'failedMore')
    return (
      <p className={text} style={indent(line.depth)}>
        Could not load this directory.&nbsp;
        <button type="button" className="link" onClick={line.kind === 'failed' ? directory?.retry : directory?.next}>
          Retry
        </button>
      </p>
    );
  return (
    <p className={text} style={indent(line.depth)}>
      Loading…
    </p>
  );
}

/** Reads one directory's pages and reports them to the tree; it renders nothing. */
function DirectoryPages({
  repositoryId,
  revision,
  directory,
  report,
}: {
  repositoryId: string;
  revision: string;
  directory: string;
  report: (directory: string, state?: DirectoryState & { next?: () => void; retry?: () => void }) => void;
}) {
  const scope = useSecurityScope();
  const pages = useInfiniteQuery(treePagesQuery(scope, repositoryId, revision, directory));
  const data: InfiniteData<BrowserCodeTree> | undefined = pages.data;
  const { fetchNextPage, refetch, hasNextPage, isFetchingNextPage, isFetchNextPageError, isError } = pages;
  useEffect(() => {
    report(directory, {
      pages: data?.pages,
      failed: isError && !data,
      more: hasNextPage,
      failedMore: isFetchNextPageError,
      next: () => {
        if (!isFetchingNextPage) void fetchNextPage();
      },
      retry: () => void refetch(),
    });
  }, [data, isError, hasNextPage, isFetchNextPageError, isFetchingNextPage]);
  useEffect(() => () => report(directory), [directory]);
  return null;
}
