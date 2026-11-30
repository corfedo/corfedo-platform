import {
  Fragment,
  useCallback,
  useEffect,
  useLayoutEffect,
  useRef,
  useState,
  type KeyboardEvent,
  type MouseEvent,
  type ReactNode,
} from 'react';
import { useInfiniteQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { defaultRangeExtractor, useVirtualizer } from '@tanstack/react-virtual';
import { ChevronRightIcon, FileIcon, RepeatIcon } from 'lucide-react';
import type { BrowserDependencyProject, BrowserDependencyTreeRow, BrowserSecurityState } from '../../../api/generated';
import { useSecurityScope } from '../../../app/context';
import { rowGaps, useScrollMargin } from '../../../components/corfedo/PageFrame';
import { Skeleton } from '@/components/ui/skeleton';
import { cn } from '@/lib/utils';
import { packageFilter } from '../../security/model';
import { SeverityBadge } from '../../security/parts';
import { treeLevelQuery, type TreeLevel } from '../data/queries';
import {
  actionUses,
  ancestorKeys,
  childKey,
  contextText,
  ecosystemLabel,
  findingsStatus,
  groupSegment,
  keyParts,
  plural,
  projectCounts,
  projectFiles,
  projectKey,
  projectName,
  projectPlace,
  rowSegment,
  rowTags,
  treeGroups,
  versionText,
} from './model';

/** What the tree shows: the projects, and for a filter or Expand all, the rows under each expanded parent; other levels load as they are shown. */
export type TreeData = {
  repositoryId: string;
  /** The repository's name for a project at its root, and its address for links. */
  repositoryName: string;
  address: string;
  revision: string;
  projects: BrowserDependencyProject[];
  /** Whether more projects follow the loaded ones; `onMoreProjects` loads them. */
  projectsMore?: boolean;
  onMoreProjects?: () => void;
  security: boolean;
  securityState?: BrowserSecurityState | null;
  fixed?: Map<string, BrowserDependencyTreeRow[]>;
};

/** The selection: the key of the clicked row and, for the lighter tint, whether another row shows the selected package version. */
export type TreeSelection = { key?: string; same: (row: BrowserDependencyTreeRow) => boolean };

type Props = TreeData & {
  expanded: ReadonlySet<string>;
  onToggle: (key: string, open: boolean) => void;
  selection: TreeSelection;
  onSelect: (row: BrowserDependencyTreeRow, key: string) => void;
  /** A row to bring into view once it is shown: its levels load until they list it, and the page scrolls only when it is out of view. */
  reveal?: string;
  onRevealed?: () => void;
};

/** One level's loaded rows and how loading stands; `total` counts every row of the level. */
export type LevelState = { rows?: BrowserDependencyTreeRow[]; failed: boolean; more: boolean; failedMore: boolean };
type LoadedLevel = LevelState & { next?: () => void; retry?: () => void };

/** One line of the tree grid. */
export type GridRow =
  | { kind: 'project'; key: string; project: BrowserDependencyProject; level: 1; open: boolean }
  | { kind: 'group'; key: string; project: BrowserDependencyProject; level: 2; label: string; count: number; open: boolean }
  | {
      kind: 'row';
      key: string;
      project: BrowserDependencyProject;
      level: number;
      row: BrowserDependencyTreeRow;
      expandable: boolean;
      open: boolean;
    }
  | { kind: 'loading' | 'failed' | 'more' | 'failedMore'; key: string; parent: string; level: number }
  | { kind: 'moreProjects'; key: string; level: 1 };

/** A level the tree reads: the rows under `parent`, read with `params`. */
export type LevelRead = { parent: string; params: TreeLevel };

/**
 * The visible rows of the tree and the levels they read. A project lists its top level (a lockfile's direct packages, then its declared
 * rows), then a group per kind of package no direct package reaches; an expanded row lists what it requires. A level shows the rows a
 * filter gives for it, or its loaded rows with a row after them for what it still has to load. Levels keep their order as pages arrive,
 * so a page only adds rows after the level's loaded ones.
 */
export function gridRows(
  data: Pick<TreeData, 'projects' | 'projectsMore' | 'revision' | 'fixed'>,
  expanded: ReadonlySet<string>,
  levels: ReadonlyMap<string, LevelState>,
): { rows: GridRow[]; reads: LevelRead[] } {
  const rows: GridRow[] = [],
    reads: LevelRead[] = [];
  const level = (project: BrowserDependencyProject, parent: string, depth: number, params: TreeLevel) => {
    const given = data.fixed?.get(parent);
    let listed = given;
    if (!given) {
      reads.push({ parent, params });
      const state = levels.get(parent);
      const status = (kind: 'loading' | 'failed' | 'more' | 'failedMore') =>
        rows.push({ kind, key: `${kind}\u0000${parent}`, parent, level: depth });
      if (!state?.rows) {
        status(state?.failed ? 'failed' : 'loading');
        return;
      }
      listed = state.rows;
      for (const row of listed) entry(project, parent, depth, row);
      if (state.failedMore) status('failedMore');
      else if (state.more) status('more');
      return;
    }
    for (const row of listed!) entry(project, parent, depth, row);
  };
  const entry = (project: BrowserDependencyProject, parent: string, depth: number, row: BrowserDependencyTreeRow) => {
    const key = childKey(parent, rowSegment(row));
    const expandable = Number(row.requirements) > 0 && !row.cycle;
    const open = expandable && expanded.has(key);
    rows.push({ kind: 'row', key, project, level: depth, row, expandable, open });
    if (open)
      level(project, key, depth + 1, {
        revision: data.revision,
        project: project.kind,
        path: project.path ?? undefined,
        parent: row.ordinal == null ? undefined : Number(row.ordinal),
        ancestors: keyParts(key).instances.slice(0, -1),
      });
  };
  for (const project of data.projects) {
    const key = projectKey(project.kind, project.path),
      open = expanded.has(key);
    rows.push({ kind: 'project', key, project, level: 1, open });
    if (!open) continue;
    const base: TreeLevel = { revision: data.revision, project: project.kind, path: project.path ?? undefined };
    if (!data.fixed || data.fixed.has(key)) level(project, key, 2, base);
    for (const group of treeGroups) {
      const groupKey = childKey(key, groupSegment(group.group)),
        count = group.count(project);
      if (data.fixed ? !data.fixed.has(groupKey) : count === 0) continue;
      const groupOpen = expanded.has(groupKey);
      rows.push({ kind: 'group', key: groupKey, project, level: 2, label: group.label, count, open: groupOpen });
      if (groupOpen) level(project, groupKey, 3, { ...base, group: group.group });
    }
  }
  if (data.projectsMore && !data.fixed) rows.push({ kind: 'moreProjects', key: 'more-projects', level: 1 });
  return { rows, reads };
}

const head = 'h-8 px-3 text-left text-xs font-medium text-muted-foreground whitespace-nowrap';
const indent = (level: number) => ({ paddingLeft: `${0.75 + (level - 1) * 1.25}rem` });
const rowClass = cn(
  'relative border-t transition-colors duration-150 ease-out first:border-t-0 focus-visible:-outline-offset-2',
  'max-md:grid max-md:grid-cols-[minmax(0,1fr)] max-md:gap-y-1 max-md:py-1.5',
);
const cell = 'h-9 px-3 py-1.5 align-middle whitespace-nowrap max-md:h-auto max-md:py-0';
const labelled =
  'max-md:flex max-md:items-baseline max-md:gap-2 max-md:before:w-20 max-md:before:shrink-0 max-md:before:text-xs max-md:before:text-muted-foreground max-md:before:content-[attr(data-label)]';
/** A row's height on wide screens (`h-9`); narrow screens stack rows into cards, which are measured. */
const rowHeight = 37;

/**
 * The repository's dependencies as a tree grid: projects, then their direct
 * packages and declared rows, then the packages each requires. Rows are keyed by their path, so a package that several packages require is
 * a full row under each, expanding in place. Only rows with requirements have a chevron. Only the rows in view render, and a level's next
 * page loads as its last loaded rows scroll into view. Expanding, collapsing and selecting change no other row and never scroll. Up and
 * Down move between rows, Home and End to the first and last, Right expands a row or enters it, Left collapses it or leaves it, Enter or
 * Space selects; one row is the tab stop.
 */
export function DependencyTree(props: Props) {
  const { expanded, onToggle } = props;
  const columns = props.security ? 3 : 2;
  const [levels, setLevels] = useState<ReadonlyMap<string, LoadedLevel>>(new Map());
  const report = useCallback(
    (parent: string, state?: LoadedLevel) =>
      setLevels((previous) => {
        const next = new Map(previous);
        if (state) next.set(parent, state);
        else next.delete(parent);
        return next;
      }),
    [],
  );
  const { rows, reads } = gridRows(props, expanded, levels);

  // The page area scrolls the tree; the rows start where the tbody does in it.
  const { scroller, ref: body, margin } = useScrollMargin<HTMLTableSectionElement>();

  // The focused row always renders, so focus survives rows loading above it or scrolling it out of view.
  const [focused, setFocused] = useState<string>();
  const focusedRow = focused === undefined ? -1 : rows.findIndex((item) => item.key === focused);
  const virtual = useVirtualizer({
    count: rows.length,
    getScrollElement: () => scroller,
    estimateSize: () => rowHeight,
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

  // A level's next page, and the next projects, load once the row after their loaded rows is rendered.
  const waiting = items
    .map((item) => rows[item.index])
    .flatMap((item) => (item?.kind === 'more' ? [item.parent] : item?.kind === 'moreProjects' ? [''] : []));
  const loaded = waiting
    .map((parent) => `${parent}\u0000${parent ? (levels.get(parent)?.rows?.length ?? 0) : props.projects.length}`)
    .join('\n');
  useEffect(() => {
    for (const parent of waiting)
      if (parent) levels.get(parent)?.next?.();
      else props.onMoreProjects?.();
  }, [loaded]);

  // A row to reveal: its levels load until they list it, then the page scrolls to it only when it is out of view.
  const revealIndex = props.reveal === undefined ? -1 : rows.findIndex((item) => item.key === props.reveal);
  useEffect(() => {
    const reveal = props.reveal;
    if (reveal === undefined) return;
    if (revealIndex >= 0) {
      const item = virtual.getVirtualItems().find((x) => x.index === revealIndex),
        view = scroller?.clientHeight ?? 0,
        top = scroller?.scrollTop ?? 0;
      if (!item || item.start < top || item.end > top + view) virtual.scrollToIndex(revealIndex, { align: 'center' });
      props.onRevealed?.();
      return;
    }
    // Follow the path to the row: wait for a level that is loading, load the next page of the level that lacks the next step.
    const path = [...ancestorKeys(reveal), reveal];
    const shown = (key: string) => rows.some((item) => item.key === key);
    if (!shown(path[0])) {
      if (props.projectsMore) props.onMoreProjects?.();
      else props.onRevealed?.();
      return;
    }
    for (let index = 1; index < path.length; index++) {
      const parent = path[index - 1],
        child = path[index];
      if (shown(child)) continue;
      if (child.split('\n').at(-1)!.startsWith('g:')) {
        props.onRevealed?.();
        return;
      }
      const state = levels.get(parent);
      if (!props.fixed?.has(parent) && !state?.rows && !state?.failed) return;
      if (state?.rows && state.more && !state.failedMore) {
        state.next?.();
        return;
      }
      break;
    }
    props.onRevealed?.();
  }, [props.reveal, revealIndex, levels, props.projects.length]);

  // Rows loading above the focused row move it; while focus is in the tree, the page follows it.
  const table = useRef<HTMLTableElement>(null);
  const followed = useRef(focusedRow);
  useLayoutEffect(() => {
    if (focusedRow >= 0 && followed.current >= 0 && focusedRow !== followed.current && table.current?.contains(document.activeElement))
      virtual.scrollToIndex(focusedRow, { align: 'auto' });
    followed.current = focusedRow;
  }, [focusedRow]);
  const pendingFocus = useRef<string>(undefined);
  useEffect(() => {
    if (!pendingFocus.current) return;
    const target = table.current?.querySelector<HTMLElement>(`tr[data-tree-key="${CSS.escape(pendingFocus.current)}"]`);
    if (target) {
      target.focus();
      pendingFocus.current = undefined;
    }
  });
  const focusRow = (index: number | undefined) => {
    const item = index === undefined ? undefined : rows[index];
    if (!item || !focusable(item)) return;
    setFocused(item.key);
    pendingFocus.current = item.key;
    virtual.scrollToIndex(index!, { align: 'auto' });
  };
  const tabStop = focusedRow >= 0 ? focusedRow : rows.findIndex(focusable);

  const keyDown = (event: KeyboardEvent<HTMLTableSectionElement>) => {
    const element = (event.target as HTMLElement).closest<HTMLTableRowElement>('tr[data-tree-key]');
    if (!element || event.target !== element) return;
    const index = rows.findIndex((item) => item.key === element.dataset.treeKey),
      item = rows[index];
    if (!item || !focusable(item)) return;
    const stops = rows.map((other, position) => (focusable(other) ? position : -1)).filter((position) => position >= 0);
    const step = (direction: 1 | -1) => stops[stops.indexOf(index) + direction];
    const open = 'open' in item ? item.open : false,
      expandable = item.kind !== 'row' || item.expandable;
    const handled = () => event.preventDefault();
    if (event.key === 'ArrowDown') {
      handled();
      focusRow(step(1));
    } else if (event.key === 'ArrowUp') {
      handled();
      focusRow(step(-1));
    } else if (event.key === 'Home') {
      handled();
      focusRow(stops[0]);
    } else if (event.key === 'End') {
      handled();
      focusRow(stops.at(-1));
    } else if (event.key === 'ArrowRight' && expandable && !open) {
      handled();
      onToggle(item.key, true);
    } else if (event.key === 'ArrowRight' && open) {
      handled();
      if (rows[index + 1]?.level === item.level + 1) focusRow(index + 1);
    } else if (event.key === 'ArrowLeft' && open) {
      handled();
      onToggle(item.key, false);
    } else if (event.key === 'ArrowLeft') {
      handled();
      focusRow(rows.findLastIndex((other, position) => position < index && focusable(other) && other.level === item.level - 1));
    } else if (event.key === 'Enter' || event.key === ' ') {
      handled();
      element.click();
    }
  };

  return (
    <div className="overflow-x-auto rounded-lg border bg-card max-md:overflow-visible">
      {reads.map((read) => (
        <LevelPages key={read.parent} repositoryId={props.repositoryId} read={read} report={report} />
      ))}
      {/* Rows keep an open preview: selecting, expanding and collapsing happen beside it. */}
      <table
        ref={table}
        role="treegrid"
        aria-label="Dependencies by project"
        aria-rowcount={rows.length + 1}
        data-preview-keep
        className="w-full border-collapse max-md:block md:table-fixed"
      >
        <thead className="sticky top-0 z-[2] bg-card shadow-[inset_0_-1px_0_var(--border)] max-md:sr-only">
          <tr aria-rowindex={1}>
            <th scope="col" className={head}>
              Package
            </th>
            <th scope="col" className={cn(head, 'w-48')}>
              Version
            </th>
            {props.security && (
              <th scope="col" className={cn(head, 'w-64')}>
                Findings
              </th>
            )}
          </tr>
        </thead>
        {/* Scroll anchoring would follow the spacer rows as they resize and move the scroll position. */}
        <tbody ref={body} onKeyDown={keyDown} className="[overflow-anchor:none] max-md:block">
          {items.map((item, position) => {
            const line = rows[item.index];
            const shared = { 'data-index': item.index, ref: virtual.measureElement, 'aria-rowindex': item.index + 2 };
            const row =
              line.kind === 'project' ? (
                <ProjectRow
                  {...props}
                  line={line}
                  shared={shared}
                  columns={columns}
                  tabbable={item.index === tabStop}
                  onFocus={() => setFocused(line.key)}
                />
              ) : line.kind === 'group' ? (
                <GroupRow {...props} line={line} shared={shared} tabbable={item.index === tabStop} onFocus={() => setFocused(line.key)} />
              ) : line.kind === 'row' ? (
                <TreeRow {...props} line={line} shared={shared} tabbable={item.index === tabStop} onFocus={() => setFocused(line.key)} />
              ) : (
                <StatusRow
                  line={line}
                  shared={shared}
                  columns={columns}
                  level={levels.get(line.kind === 'moreProjects' ? '' : line.parent)}
                />
              );
            return (
              <Fragment key={line.key}>
                {gaps.before[position] > 0 && <tr aria-hidden="true" className="max-md:block" style={{ height: gaps.before[position] }} />}
                {row}
              </Fragment>
            );
          })}
          {gaps.after > 0 && <tr aria-hidden="true" className="max-md:block" style={{ height: gaps.after }} />}
        </tbody>
      </table>
    </div>
  );
}

const focusable = (row: GridRow) => row.kind === 'project' || row.kind === 'group' || row.kind === 'row';

type Shared = { 'data-index': number; ref: (element: Element | null) => void; 'aria-rowindex': number };

function ProjectRow(
  props: Props & { line: Extract<GridRow, { kind: 'project' }>; shared: Shared; columns: number; tabbable: boolean; onFocus: () => void },
) {
  const {
    line: { project, key, open },
    columns,
  } = props;
  return (
    <tr
      {...props.shared}
      data-tree-key={key}
      role="row"
      aria-level={1}
      aria-expanded={open}
      tabIndex={props.tabbable ? 0 : -1}
      onFocus={props.onFocus}
      onClick={() => props.onToggle(key, !open)}
      className={cn(rowClass, 'cursor-pointer bg-muted/50 hover:bg-accent')}
    >
      <td className={cn(cell, 'max-md:whitespace-normal')} colSpan={props.security ? columns - 1 : columns}>
        <span className="flex min-w-0 items-center gap-2">
          <Chevron open={open} label={projectName(project, props.repositoryName)} onToggle={() => props.onToggle(key, !open)} />
          <FileIcon className="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
          <span className="font-medium">{projectName(project, props.repositoryName)}</span>
          <Tag>{ecosystemLabel(project)}</Tag>
          {projectPlace(project) && (
            <span className="min-w-0 truncate font-mono text-code text-muted-foreground" title={projectFiles(project)}>
              {projectPlace(project)}
            </span>
          )}
          <span className="ml-auto shrink-0 pl-3 text-muted-foreground tabular max-md:hidden">{projectCounts(project)}</span>
        </span>
        <span className="hidden text-muted-foreground tabular max-md:block">{projectCounts(project)}</span>
      </td>
      {props.security && (
        <td data-label="Findings" className={cn(cell, labelled, 'max-md:empty:hidden')}>
          {Number(project.withFindings ?? 0) > 0 && (
            <span className="inline-flex items-center gap-1.5 text-muted-foreground tabular">
              {Number(project.withFindings).toLocaleString('en-US')} with findings
              {project.severity && <SeverityBadge severity={project.severity} />}
            </span>
          )}
        </td>
      )}
    </tr>
  );
}

function GroupRow(props: Props & { line: Extract<GridRow, { kind: 'group' }>; shared: Shared; tabbable: boolean; onFocus: () => void }) {
  const { key, open, label, count } = props.line;
  return (
    <tr
      {...props.shared}
      data-tree-key={key}
      role="row"
      aria-level={2}
      aria-expanded={open}
      tabIndex={props.tabbable ? 0 : -1}
      onFocus={props.onFocus}
      onClick={() => props.onToggle(key, !open)}
      className={cn(rowClass, 'cursor-pointer hover:bg-accent')}
    >
      <td className={cell} style={indent(2)} colSpan={props.security ? 3 : 2}>
        <span className="flex items-center gap-2 text-muted-foreground">
          <Chevron open={open} label={label} onToggle={() => props.onToggle(key, !open)} />
          {label}
          {count > 0 && <span className="text-xs tabular">{plural(count, 'package', 'packages')}</span>}
        </span>
      </td>
    </tr>
  );
}

function StatusRow({
  line,
  shared,
  columns,
  level,
}: {
  line: Extract<GridRow, { kind: 'loading' | 'failed' | 'more' | 'failedMore' | 'moreProjects' }>;
  shared: Shared;
  columns: number;
  level?: LoadedLevel;
}) {
  return (
    <tr {...shared} className={rowClass}>
      <td colSpan={columns} className={cell} style={indent(line.level)}>
        {line.kind === 'failed' || line.kind === 'failedMore' ? (
          <span className="text-danger">
            These dependencies could not be loaded.{' '}
            <button type="button" className="link" onClick={line.kind === 'failed' ? level?.retry : level?.next}>
              Retry
            </button>
          </span>
        ) : (
          <Skeleton className="inline-block h-3 w-40 align-middle" />
        )}
      </td>
    </tr>
  );
}

function TreeRow(props: Props & { line: Extract<GridRow, { kind: 'row' }>; shared: Shared; tabbable: boolean; onFocus: () => void }) {
  const {
    line: { row, key: rowKey, level, expandable, open },
    selection,
  } = props;
  const selected = selection.key === rowKey && selection.same(row);
  const tinted = !selected && selection.same(row);
  const select = (event: MouseEvent) => {
    if (!(event.target as Element).closest('a, button')) props.onSelect(row, rowKey);
  };
  const tags = rowTags(row);
  const spread = row.kind === 'Requirement' && row.ecosystem === 'GithubActions' ? actionUses(row) : undefined;
  return (
    <tr
      {...props.shared}
      data-tree-key={rowKey}
      role="row"
      aria-level={level}
      aria-expanded={expandable ? open : undefined}
      aria-selected={selected}
      tabIndex={props.tabbable ? 0 : -1}
      onFocus={props.onFocus}
      onClick={select}
      className={cn(
        rowClass,
        'cursor-pointer hover:bg-accent active:bg-foreground/10',
        selected && 'bg-selected shadow-[inset_2px_0_0_var(--primary)] hover:bg-selected',
        tinted && 'bg-selected/50',
      )}
    >
      <td className={cn(cell, 'max-md:whitespace-normal')} style={indent(level)}>
        <span className="flex min-w-0 items-center gap-2">
          {expandable ? (
            <Chevron open={open} label={row.name} onToggle={() => props.onToggle(rowKey, !open)} />
          ) : (
            <span className="size-6 shrink-0" />
          )}
          <span className="truncate font-mono text-code" title={row.name}>
            {row.name}
          </span>
          {tags.map((tag) => (
            <Tag key={tag}>{tag}</Tag>
          ))}
          {row.cycle && (
            <span className="inline-flex items-center gap-1 text-xs text-muted-foreground">
              <RepeatIcon className="size-3" aria-hidden="true" />
              cycle
            </span>
          )}
          {spread && <span className="min-w-0 truncate text-xs text-muted-foreground">{spread}</span>}
          {!spread && row.kind === 'Requirement' && row.ecosystem === 'GithubActions' && (
            <span className="min-w-0 truncate font-mono text-xs text-muted-foreground">
              {row.path.slice(row.path.lastIndexOf('/') + 1)}
            </span>
          )}
          {!spread && contextText(row, row.kind === 'Requirement') && (
            <span
              className="min-w-0 truncate font-mono text-xs text-muted-foreground"
              title={contextText(row, row.kind === 'Requirement', true)}
            >
              {contextText(row, row.kind === 'Requirement')}
            </span>
          )}
        </span>
      </td>
      <td data-label="Version" className={cn(cell, labelled, 'max-w-48 truncate')}>
        <span className="inline-flex min-w-0 items-center gap-1.5">
          <span title={row.text} className="truncate font-mono text-code">
            {versionText(row) || '—'}
          </span>
          {row.kind === 'Requirement' && row.ecosystem !== 'GithubActions' && row.ecosystem !== 'Docker' && (
            <span className="text-xs text-muted-foreground">declared</span>
          )}
        </span>
      </td>
      {props.security && (
        <td data-label="Findings" className={cn(cell, labelled, 'whitespace-normal')}>
          <FindingsCell {...props} project={props.line.project} row={row} open={open} />
        </td>
      )}
    </tr>
  );
}

/** Reads one level's pages and reports them to the tree; it renders nothing. */
function LevelPages({
  repositoryId,
  read,
  report,
}: {
  repositoryId: string;
  read: LevelRead;
  report: (parent: string, state?: LoadedLevel) => void;
}) {
  const scope = useSecurityScope();
  const query = useInfiniteQuery(treeLevelQuery(scope, repositoryId, read.params));
  const { data, isError, hasNextPage, isFetchNextPageError, isFetchingNextPage, fetchNextPage, refetch } = query;
  useEffect(() => {
    report(read.parent, {
      rows: data?.pages.flatMap((page) => page.rows),
      failed: isError && !data,
      more: hasNextPage,
      failedMore: isFetchNextPageError,
      next: () => {
        if (!isFetchingNextPage) void fetchNextPage();
      },
      retry: () => void refetch(),
    });
  }, [data, isError, hasNextPage, isFetchNextPageError, isFetchingNextPage]);
  useEffect(() => () => report(read.parent), [read.parent]);
  return null;
}

/**
 * A row's findings cell (findingsStatus): why advisories are not matched against it, its own open and uncertain findings linking
 * to the repository's findings for its version, a range that allows affected versions, or the analysis state when it is not current; while collapsed, the affected
 * packages below it. A clean row says nothing: the line above the tree says what that means.
 */
function FindingsCell({
  row,
  open,
  securityState,
  address,
}: Props & { project: BrowserDependencyProject; row: BrowserDependencyTreeRow; open: boolean }) {
  const security = row.security;
  if (!security) return null;
  const status = findingsStatus(row, securityState);
  const below =
    !open && Number(security.below) > 0 ? (
      <span className="inline-flex items-center gap-1.5 text-xs text-muted-foreground">
        {Number(security.below).toLocaleString('en-US')} below
        {security.belowSeverity && (
          <>
            {' '}
            · <SeverityBadge severity={security.belowSeverity} />
          </>
        )}
      </span>
    ) : null;
  const own = status.kind === 'findings' && (
    <>
      {security.severity && <SeverityBadge severity={security.severity} />}
      <Link
        to="/repositories/$repository/security"
        params={{ repository: address }}
        search={{
          package: packageFilter({ ecosystem: row.ecosystem, name: row.canonicalName }),
          version: security.subject ?? undefined,
          state: 'open,uncertain',
        }}
        className="link tabular"
      >
        {[
          Number(security.openFindings) > 0 && `${Number(security.openFindings).toLocaleString('en-US')} open`,
          Number(security.uncertainFindings) > 0 && `${Number(security.uncertainFindings).toLocaleString('en-US')} uncertain`,
        ]
          .filter(Boolean)
          .join(' · ')}
      </Link>
    </>
  );
  const text =
    status.kind === 'reason' ? (
      <span className="text-muted-foreground" title={status.reason}>
        {status.label}
      </span>
    ) : status.kind === 'partial' ? (
      <span title={status.reason}>{status.label}</span>
    ) : status.kind === 'state' && !below ? (
      <span className="text-muted-foreground">{status.text}</span>
    ) : null;
  if (!own && !text && !below) return null;
  return (
    <span className="inline-flex flex-wrap items-center gap-x-1.5 gap-y-0.5">
      {own}
      {text}
      {below}
    </span>
  );
}

function Chevron({ open, label, onToggle }: { open: boolean; label: string; onToggle: () => void }) {
  return (
    <button
      type="button"
      tabIndex={-1}
      aria-label={`${open ? 'Collapse' : 'Expand'} ${label}`}
      onClick={(event) => {
        event.stopPropagation();
        onToggle();
      }}
      className="inline-flex size-6 shrink-0 items-center justify-center rounded-sm text-muted-foreground hover:bg-accent hover:text-foreground"
    >
      <ChevronRightIcon className={cn('size-4 transition-transform duration-150', open && 'rotate-90')} aria-hidden="true" />
    </button>
  );
}

export function Tag({ children }: { children: ReactNode }) {
  return <span className="inline-flex h-5 shrink-0 items-center rounded-sm bg-muted px-1.5 text-xs text-muted-foreground">{children}</span>;
}
