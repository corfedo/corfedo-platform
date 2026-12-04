import {
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type KeyboardEvent,
  type MouseEvent,
  type PointerEvent,
  type Ref,
  type RefObject,
} from 'react';
import { useQuery } from '@tanstack/react-query';
import { Link, useNavigate, useParams, useSearch } from '@tanstack/react-router';
import { useVirtualizer } from '@tanstack/react-virtual';
import { CheckIcon, ChevronRightIcon, FilterIcon, MessageSquareIcon, RotateCcwIcon, XIcon } from 'lucide-react';
import type { BrowserRunTrace, BrowserTraceNode } from '../../api/generated';
import { BrowserError } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { PageTitle } from '../../components/Primitives';
import { PreviewAside, useMinWidth } from '../../components/corfedo/PreviewAside';
import { formatDateTime } from '../../lib/time';
import { Highlighted } from '../search/query/Highlighted';
import { QueryState } from '../security/parts';
import { findings, stepOutcome, timeSplit, totals, type Finding } from './insights';
import {
  buildTree,
  cancellationNote,
  count,
  formatCost,
  formatDuration,
  formatStarted,
  formatTokens,
  hasLevel,
  headline,
  isTerminal,
  nodeCost,
  operation,
  originLabels,
  outcomeNote,
  pageRows,
  rowParents,
  runName,
  spanMs,
  visibleRows,
  type Span,
  type TraceRow,
  type TraceTree,
} from './model';
import { NodeDetails } from './NodeDetails';
import { CancelRun } from './CancelRun';
import { AdministratorNote, Callout, nodeIcon, revealsContent, StatusBadge, StatusText } from './parts';
import { traceQuery } from './queries';
import { openedFrom } from './RunsPage';
import { shareFills, TraceFindings, TraceSummary } from './TraceOverview';
import type { RunList, TraceSearch } from './url';
import { useNow } from './useNow';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { cn } from '@/lib/utils';
import { NotFound } from '../../components/corfedo/NotFound';

/** A running trace refetches its structure at this interval until the run ends. */
const refreshMs = 2_000;
const narrowHidden = '@max-3xl:hidden';

/** `/traces/:runId`: one of the actor's own runs, under AI traces. */
export function TracePage() {
  const { runId } = useParams({ from: '/workspace/traces/$runId' });
  const search = useSearch({ from: '/workspace/traces/$runId' }) as TraceSearch;
  const navigate = useNavigate({ from: '/traces/$runId' });
  return <Trace list="mine" runId={runId} node={search.node} onSelect={(node) => void navigate({ search: { node }, replace: true })} />;
}

/** `/settings/traces/:runId`: any run of the workspace, under AI traces in Settings. */
export function AgentRunTracePage() {
  const { runId } = useParams({ from: '/workspace/settings/traces/$runId' });
  const search = useSearch({ from: '/workspace/settings/traces/$runId' }) as TraceSearch;
  const navigate = useNavigate({ from: '/settings/traces/$runId' });
  return <Trace list="all" runId={runId} node={search.node} onSelect={(node) => void navigate({ search: { node }, replace: true })} />;
}

/**
 * One run's trace, full width: the header, the run's summary and findings, and the tree table with its timeline; the selected row's
 * details open in the overlay preview. The run is read in the list's scope; the Settings
 * list adds the administrator note.
 */
function Trace({
  list,
  runId,
  node,
  onSelect: select,
}: {
  list: RunList;
  runId: string;
  node?: string;
  onSelect: (node: string | undefined) => void;
}) {
  const scope = useSecurityScope();
  const trace = useQuery({
    ...traceQuery(scope, list, runId),
    refetchInterval: (query) => (query.state.data && !isTerminal(query.state.data.run.status) ? refreshMs : false),
  });
  const running = trace.data !== undefined && !isTerminal(trace.data.run.status);
  const now = useNow(running ? 1_000 : undefined);
  const nodes = trace.data?.nodes;
  const tree = useMemo(() => nodes && buildTree(nodes), [nodes]);
  const selected = node && tree?.nodes.get(node);
  const [toggled, setToggled] = useState<ReadonlySet<string>>(new Set());
  const [findingsOpen, setFindingsOpen] = useState<boolean>();
  const [findingKey, setFindingKey] = useState<string>();
  const scroller = useRef<HTMLDivElement>(null);

  const page = 'w-full px-6 pt-11 pb-12 max-sm:px-4 max-sm:pt-6';
  if (trace.error instanceof BrowserError && trace.error.status === 404)
    return (
      <NotFound
        title="Trace not found"
        action={list === 'mine' ? <Link to="/traces">AI traces</Link> : <Link to="/settings/traces">AI traces</Link>}
      >
        It doesn’t exist, or you don’t have access to it.
      </NotFound>
    );
  if (!trace.data || !tree)
    return (
      <div className={cn(page, 'mx-auto max-w-7xl')}>
        <PageTitle title="Trace" trail={<RunsLink runId={runId} list={list} />} />
        <QueryState query={trace} loading="Loading trace…" />
      </div>
    );
  const run = trace.data.run;
  const start = Date.parse(run.createdAt);
  const end = run.completedAt ? Date.parse(run.completedAt) : now;
  const found = findings(tree, start, end, now);
  const finding = found.find((item) => item.key === findingKey);
  const open = findingsOpen ?? found.some((item) => item.severity !== 'insight');
  // Showing a finding's rows expands the rows they are under.
  const showFinding = (key: string | undefined) => {
    setFindingKey(key);
    const shown = found.find((item) => item.key === key);
    if (!shown) return;
    const parents = rowParents(tree);
    setToggled((previous) => {
      const next = new Set(previous);
      for (const id of shown.nodes)
        for (let parent = parents.get(id); parent; parent = parents.get(parent)) {
          if (tree.expandedByDefault.has(parent)) next.delete(parent);
          else next.add(parent);
        }
      return next;
    });
  };
  return (
    <div data-page-fill className="relative flex h-full">
      <div ref={scroller} className="min-w-0 flex-1 overflow-y-auto overscroll-y-none scrollbar-thin">
        <div className={page}>
          <Header list={list} trace={trace.data} stale={trace.isRefetchError} retry={() => void trace.refetch()} />
          {list === 'all' && (
            <AdministratorNote>
              You’re viewing {run.actorName ? `${run.actorName}’s trace` : 'the trace of an unnamed account'} with administrator access.
              {revealsContent(trace.data.levels) && ' Viewing the content of another member’s trace is recorded in the audit log.'}
            </AdministratorNote>
          )}
          {trace.data.contentNeedsRepositories && <Callout>Content needs access to every repository the answer could read.</Callout>}
          <TraceSummary
            duration={end - start}
            totals={totals(tree)}
            split={timeSplit(tree, start, end, now)}
            cost={hasLevel(trace.data.levels, 'costs') ? (trace.data.nodes[0]?.totalCost ?? null) : undefined}
            costCap={run.costCap}
          />
          {found.length > 0 && (
            <TraceFindings findings={found} open={open} onOpenChange={setFindingsOpen} selected={finding?.key} onSelect={showFinding} />
          )}
          <TraceTable
            scroller={scroller}
            trace={trace.data}
            tree={tree}
            now={now}
            toggled={toggled}
            onToggled={setToggled}
            selected={node}
            onSelect={select}
            finding={finding}
            onClearFinding={() => setFindingKey(undefined)}
          />
        </div>
      </div>
      <PreviewAside overlay token={selected ? selected.nodeId : undefined} onClose={() => select(undefined)}>
        {(token) => {
          const node = tree.nodes.get(token);
          // The root agent's details read the run node, which adds the run's inputs to the agent's starting context.
          return (
            node && (
              <NodeDetails
                key={token}
                list={list}
                runId={runId}
                node={node}
                detailId={node === tree.root ? 'run' : token}
                subagent={tree.subagents.get(token)}
                traceContent={hasLevel(trace.data.levels, 'content')}
                now={now}
                onClose={() => select(undefined)}
              />
            )
          );
        }}
      </PreviewAside>
    </div>
  );
}

/** Back to the trace's list, with the filters and page it was opened from. */
function RunsLink({ runId, list }: { runId: string; list: RunList }) {
  const from = openedFrom(runId, list);
  const className = 'hover:text-foreground hover:underline';
  return list === 'mine' ? (
    <Link to="/traces" search={from ?? {}} className={className}>
      AI traces
    </Link>
  ) : (
    <Link to="/settings/traces" search={from ?? {}} className={className}>
      AI traces
    </Link>
  );
}

/** The question, conversation and turn, and one line of facts; duration and cost are in the summary below. */
function Header({ list, trace, stale, retry }: { list: RunList; trace: BrowserRunTrace; stale: boolean; retry: () => void }) {
  const run = trace.run;
  const client = [run.clientName, run.clientVersion].filter(Boolean).join(' ');
  const facts = [
    run.actorName ?? 'Unnamed account',
    [originLabels[run.origin], client].filter(Boolean).join(' · '),
    `${run.profileName ?? 'Profile unavailable'} profile · ${run.model}`,
    formatStarted(run.createdAt),
  ];
  const note = outcomeNote(run.outcome, run.failureCategory);
  const name = runName(run);
  const question = name.question && headline(name.question);
  // Conversations started over MCP continue only there, so the Web cannot open them.
  const open = run.conversationOwned && run.origin !== 'Mcp' && (
    <Button asChild variant="outline">
      <Link to="/threads/$threadId" params={{ threadId: run.conversationId }}>
        <MessageSquareIcon />
        Open conversation
      </Link>
    </Button>
  );
  // Administrators cancel unfinished runs from the Settings trace.
  const cancel = list === 'all' && !isTerminal(run.status) && <CancelRun runId={run.runId} />;
  const cancelled = cancellationNote(run);
  return (
    <>
      <PageTitle
        title={question ?? `Run · ${formatStarted(run.createdAt)}`}
        page={question ?? 'Run'}
        trail={<RunsLink runId={run.runId} list={list} />}
        actions={
          open || cancel ? (
            <>
              {cancel}
              {open}
            </>
          ) : undefined
        }
      >
        {name.detail}
      </PageTitle>
      <div className="-mt-3 mb-4 grid gap-1">
        <p className="flex flex-wrap items-center gap-x-4 gap-y-1 text-muted-foreground">
          <StatusBadge status={run.status} outcome={run.outcome} />
          {facts.map((fact, index) => (
            <span key={index} className="tabular" title={index === 3 ? formatDateTime(run.createdAt) : undefined}>
              {fact}
            </span>
          ))}
          {stale && (
            <span role="status" className="text-warning">
              Not updated ·{' '}
              <Button variant="link" size="sm" className="h-auto p-0" onClick={retry}>
                Retry
              </Button>
            </span>
          )}
        </p>
        {note && <p className="text-danger">{note}</p>}
        {cancelled && (
          <p
            className="text-muted-foreground"
            title={run.cancellationRequestedAt ? formatDateTime(run.cancellationRequestedAt) : undefined}
          >
            {cancelled}
          </p>
        )}
      </div>
    </>
  );
}

/** Gridline steps of the time axis; the axis takes the smallest that leaves at most eight lines. */
const tickSteps = [
  1, 2, 5, 10, 20, 50, 100, 200, 500, 1_000, 2_000, 5_000, 10_000, 20_000, 30_000, 60_000, 120_000, 300_000, 600_000, 1_200_000, 1_800_000,
  3_600_000,
];

/** The axis lines between `from` and `to`, in milliseconds since the run started. */
export function ticks(from: number, to: number) {
  const step = tickSteps.find((value) => (to - from) / value <= 8) ?? 7_200_000;
  const lines: number[] = [];
  for (let at = Math.ceil(from / step) * step; at <= to; at += step) lines.push(at);
  return lines;
}

/** An axis line's time: whole seconds and minutes without decimals ("20 s", "1 min", "1 min 20 s"), shorter spans as durations. */
export function tickLabel(at: number) {
  if (at === 0) return '0';
  if (at < 1_000 || at % 1_000 !== 0) return formatDuration(at);
  const seconds = at / 1_000;
  if (seconds < 60) return `${seconds} s`;
  return seconds % 60 === 0 ? `${seconds / 60} min` : `${Math.floor(seconds / 60)} min ${seconds % 60} s`;
}

/** A drag across the timeline narrower than this is a click. */
const dragPx = 6;

type TimeWindow = { from: number; to: number };
type Kind = 'model_call' | 'tool';

/**
 * The tree table: one row per node with its operation and status, its timeline bar on the run's time axis, tokens and, with Costs, cost.
 * Rows with children expand and collapse; expansion is kept across refreshes. Selecting a row opens its details. Dragging across the
 * timeline zooms it to the dragged range. The filter dims rows that do not match, the kind chips hide model or tool calls, and a selected
 * finding dims every row but its own. Only the rows in view of the page's scroll area are rendered.
 */
function TraceTable({
  scroller,
  trace,
  tree,
  now,
  toggled,
  onToggled,
  selected,
  onSelect,
  finding,
  onClearFinding,
}: {
  scroller: RefObject<HTMLDivElement | null>;
  trace: BrowserRunTrace;
  tree: TraceTree;
  now: number;
  toggled: ReadonlySet<string>;
  onToggled: (toggled: ReadonlySet<string>) => void;
  selected?: string;
  onSelect: (node: string) => void;
  finding?: Finding;
  onClearFinding: () => void;
}) {
  const [shown, setShown] = useState<ReadonlyMap<string, number>>(new Map());
  const [view, setView] = useState<TimeWindow>();
  const [filter, setFilter] = useState('');
  const [hidden, setHidden] = useState<ReadonlySet<Kind>>(new Set());
  const rows = useMemo(
    () => visibleRows(tree, toggled, shown).filter((row) => row.kind === 'more' || !hidden.has(row.node.kind as Kind)),
    [tree, toggled, shown, hidden],
  );
  const wide = useMinWidth(768);
  const costs = hasLevel(trace.levels, 'costs');
  const start = Date.parse(trace.run.createdAt);
  const span = Math.max(1, (trace.run.completedAt ? Date.parse(trace.run.completedAt) : now) - start);
  const axis = view ?? { from: 0, to: span };
  const lines = ticks(axis.from, axis.to);
  const maxInput = Math.max(1, ...trace.nodes.filter((node) => node.kind === 'model_call').map((node) => count(node.inputTokens) ?? 0));
  const query = filter.trim().toLowerCase();
  const lit = finding && new Set(finding.nodes);
  const toggle = (id: string) => {
    const next = new Set(toggled);
    if (!next.delete(id)) next.add(id);
    onToggled(next);
  };
  const expandable = [...tree.children].filter(([, items]) => items.length > 0).map(([id]) => id);
  const allExpanded = expandable.every((id) => tree.expandedByDefault.has(id) !== toggled.has(id));
  const expandAll = () =>
    onToggled(
      new Set(
        expandable.filter((id) =>
          allExpanded ? id !== tree.root?.nodeId && tree.expandedByDefault.has(id) : !tree.expandedByDefault.has(id),
        ),
      ),
    );

  // The time cursor and the zoom selection follow the pointer without rendering the table.
  const frame = useRef<HTMLDivElement>(null);
  const body = useRef<HTMLTableSectionElement>(null);
  // Where the rows start in the scroll area, which moves when the summary or findings above the table change height.
  const [margin, setMargin] = useState(0);
  const measure = () => {
    const area = scroller.current,
      rowsTop = body.current;
    if (!area || !rowsTop) return;
    const next = rowsTop.getBoundingClientRect().top - area.getBoundingClientRect().top + area.scrollTop;
    setMargin((current) => (Math.abs(current - next) < 0.5 ? current : next));
  };
  useLayoutEffect(measure);
  useEffect(() => {
    const content = scroller.current?.firstElementChild;
    if (!content) return;
    const observer = new ResizeObserver(measure);
    observer.observe(content);
    return () => observer.disconnect();
  }, []);
  const virtual = useVirtualizer({
    count: rows.length,
    getScrollElement: () => scroller.current,
    estimateSize: () => rowHeight,
    overscan: 12,
    scrollMargin: margin,
    getItemKey: (index) => rowKey(rows[index]),
  });
  const items = virtual.getVirtualItems();
  const before = items.length ? items[0].start - margin : 0;
  const after = items.length ? virtual.getTotalSize() - (items[items.length - 1].end - margin) : 0;
  const timeline = useRef<HTMLTableCellElement>(null);
  const cursor = useRef<HTMLDivElement>(null);
  const cursorTime = useRef<HTMLSpanElement>(null);
  const range = useRef<HTMLDivElement>(null);
  const drag = useRef<{ x: number; moved: boolean }>(undefined);
  // A drag ends in a click on the row under the pointer, which does not select it.
  const dragged = useRef(false);
  const timeAt = (x: number) => {
    const box = timeline.current!.getBoundingClientRect();
    return axis.from + Math.min(1, Math.max(0, (x - box.left) / box.width)) * (axis.to - axis.from);
  };
  const onTimeline = (x: number) => {
    const box = timeline.current?.getBoundingClientRect();
    return !!box && box.width > 0 && x >= box.left && x <= box.right;
  };
  const place = (element: HTMLElement | null, left: number, width?: number) => {
    if (!element) return;
    element.style.left = `${left}px`;
    if (width !== undefined) element.style.width = `${width}px`;
  };
  const pointerMove = (event: PointerEvent<HTMLDivElement>) => {
    // Overlays are placed in the frame's scrolled content.
    const origin = frame.current!.getBoundingClientRect().left - frame.current!.scrollLeft;
    const inside = onTimeline(event.clientX);
    cursor.current!.hidden = !inside;
    if (inside) {
      place(cursor.current, event.clientX - origin);
      cursorTime.current!.textContent = formatDuration(timeAt(event.clientX));
    }
    if (!drag.current) return;
    // The table takes the pointer only once a drag starts, so a click still reaches the row under it.
    if (!drag.current.moved && Math.abs(event.clientX - drag.current.x) > dragPx) {
      drag.current.moved = true;
      event.currentTarget.setPointerCapture(event.pointerId);
    }
    range.current!.hidden = !drag.current.moved;
    const from = Math.min(drag.current.x, event.clientX),
      to = Math.max(drag.current.x, event.clientX);
    place(range.current, from - origin, to - from);
  };
  const pointerDown = (event: PointerEvent<HTMLDivElement>) => {
    if (event.button !== 0 || !onTimeline(event.clientX) || (event.target instanceof Element && event.target.closest('button, a, input')))
      return;
    drag.current = { x: event.clientX, moved: false };
  };
  const pointerUp = (event: PointerEvent<HTMLDivElement>) => {
    const started = drag.current;
    drag.current = undefined;
    range.current!.hidden = true;
    dragged.current = !!started?.moved;
    window.setTimeout(() => {
      dragged.current = false;
    });
    if (!started?.moved) return;
    const from = timeAt(Math.min(started.x, event.clientX)),
      to = timeAt(Math.max(started.x, event.clientX));
    if (to - from >= 1) setView({ from, to });
  };

  const choose = (event: MouseEvent | KeyboardEvent, node: string) => {
    if (event.target instanceof Element && event.target.closest('button, a')) return;
    if ('key' in event) {
      if (event.key === 'ArrowRight' || event.key === 'ArrowLeft') {
        const row = rows.find((item) => item.kind === 'node' && item.node.nodeId === node);
        if (row?.kind === 'node' && row.childCount > 0 && row.expanded === (event.key === 'ArrowLeft')) {
          event.preventDefault();
          toggle(node);
        }
        return;
      }
      if (event.key !== 'Enter' && event.key !== ' ') return;
      event.preventDefault();
    } else if (dragged.current) return;
    onSelect(node);
  };
  const counts = useMemo(() => {
    const result: Record<Kind, number> = { model_call: 0, tool: 0 };
    for (const node of tree.nodes.values()) if (node.kind === 'model_call' || node.kind === 'tool') result[node.kind]++;
    return result;
  }, [tree]);
  // A legend that toggles its rows: a shown kind has a check, its colour and a background; a hidden one is a muted label with a hollow swatch.
  const kindChip = (kind: Kind, label: string, swatch: string) => {
    const shown = !hidden.has(kind);
    return (
      <Button
        variant="ghost"
        size="sm"
        aria-pressed={shown}
        className={cn(shown ? 'bg-selected hover:bg-selected' : 'text-muted-foreground')}
        onClick={() =>
          setHidden((previous) => {
            const next = new Set(previous);
            if (!next.delete(kind)) next.add(kind);
            return next;
          })
        }
      >
        <CheckIcon className={cn(!shown && 'invisible')} aria-hidden="true" />
        <span aria-hidden="true" className={cn('size-2.5 rounded-sm', shown ? swatch : 'border border-muted-foreground/60')} />
        {label}
        <span className="text-muted-foreground tabular">{counts[kind]}</span>
      </Button>
    );
  };
  const head = 'h-8 px-3 text-left text-xs font-medium text-muted-foreground whitespace-nowrap @max-lg:px-2';
  const indent = wide ? 16 : 12;
  return (
    <>
      <div className="mb-3 flex flex-wrap items-center gap-2">
        <label className="flex h-8 items-center gap-2 rounded-md border border-input bg-card px-2.5 text-muted-foreground focus-within:ring-2 focus-within:ring-ring">
          <FilterIcon className="size-4" aria-hidden="true" />
          <input
            value={filter}
            onChange={(event) => setFilter(event.target.value)}
            placeholder="Filter rows: tool, path, query…"
            aria-label="Filter rows"
            className="w-56 bg-transparent text-foreground outline-none placeholder:text-muted-foreground"
          />
        </label>
        <span role="group" aria-label="Show rows" className="flex items-center gap-1">
          <span aria-hidden="true" className="mr-1 text-xs text-muted-foreground">
            Show
          </span>
          {kindChip('model_call', 'Model calls', fills.model_call)}
          {kindChip('tool', 'Tool calls', fills.tool)}
        </span>
        {finding && (
          <Badge variant="default" className="h-8 gap-1.5 rounded-md bg-selected pr-1 pl-2.5 text-sm font-normal">
            {finding.title}
            <Button variant="ghost" size="icon-sm" className="size-6" aria-label="Show every row" onClick={onClearFinding}>
              <XIcon />
            </Button>
          </Badge>
        )}
        <span className="ml-auto flex items-center gap-2">
          {view ? (
            <>
              <span className="text-xs text-muted-foreground tabular">
                Showing {formatDuration(view.from)} – {formatDuration(view.to)}
              </span>
              <Button variant="outline" size="sm" onClick={() => setView(undefined)}>
                <RotateCcwIcon />
                Reset zoom
              </Button>
            </>
          ) : (
            <span className="text-xs text-muted-foreground max-md:hidden">Drag across the timeline to zoom</span>
          )}
          <Button variant="ghost" size="sm" onClick={expandAll}>
            {allExpanded ? 'Collapse all' : 'Expand all'}
          </Button>
        </span>
      </div>
      <div
        ref={frame}
        className="relative @container overflow-x-auto rounded-lg border bg-card select-none"
        onPointerMove={pointerMove}
        onPointerDown={pointerDown}
        onPointerUp={pointerUp}
        onPointerLeave={() => {
          if (cursor.current) cursor.current.hidden = true;
        }}
      >
        <table
          role="treegrid"
          aria-label="Run trace"
          aria-rowcount={rows.length + 1}
          className="w-full table-fixed border-collapse text-sm"
        >
          <thead className="shadow-[inset_0_-1px_0_var(--border)]">
            <tr aria-rowindex={1}>
              <th scope="col" className={cn(head, 'w-[clamp(22rem,34%,36rem)] @max-3xl:w-auto')}>
                Operation
              </th>
              <th ref={timeline} scope="col" className={cn(head, 'relative px-0', narrowHidden)}>
                <span className="sr-only">Timeline</span>
                {lines.map((at) => (
                  <span
                    key={at}
                    aria-hidden="true"
                    className="absolute top-2 -translate-x-1/2 font-normal tabular"
                    style={{ left: `${((at - axis.from) / (axis.to - axis.from)) * 100}%` }}
                  >
                    {tickLabel(at)}
                  </span>
                ))}
              </th>
              <th scope="col" className={cn(head, 'w-20 text-right @3xl:hidden')}>
                Time
              </th>
              <th scope="col" className={cn(head, 'w-32 text-right', narrowHidden)}>
                Tokens in / out
              </th>
              {costs && (
                <th scope="col" className={cn(head, 'w-28 text-right')}>
                  Cost
                </th>
              )}
            </tr>
          </thead>
          {/* Scroll anchoring would follow the spacer rows as they resize and move the scroll position. */}
          <tbody ref={body} className="[overflow-anchor:none]">
            {before > 0 && <tr aria-hidden="true" style={{ height: before }} />}
            {items.map((item) => {
              const row = rows[item.index];
              return row.kind === 'more' ? (
                <tr key={item.key} ref={virtual.measureElement} data-index={item.index} aria-rowindex={item.index + 2} className="border-t">
                  <td colSpan={5} className="h-9 px-3" style={{ paddingLeft: 12 + row.level * indent + 24 }}>
                    <Button
                      variant="link"
                      size="sm"
                      className="h-auto p-0"
                      onClick={() =>
                        setShown((previous) => new Map(previous).set(row.parentId, (previous.get(row.parentId) ?? pageRows) + pageRows))
                      }
                    >
                      Show {Math.min(pageRows, row.remaining)} more
                    </Button>
                    <span className="ml-2 text-muted-foreground">{row.remaining} not shown</span>
                  </td>
                </tr>
              ) : (
                <NodeRow
                  key={item.key}
                  measure={virtual.measureElement}
                  index={item.index}
                  row={row}
                  tree={tree}
                  waits={tree.waits.get(row.node.nodeId)}
                  indent={indent}
                  costs={costs}
                  now={now}
                  start={start}
                  axis={axis}
                  lines={lines}
                  maxInput={maxInput}
                  selected={row.node.nodeId === selected}
                  lit={lit ? lit.has(row.node.nodeId) : undefined}
                  dim={!!query && !matches(row.node, tree, query)}
                  onToggle={toggle}
                  onChoose={choose}
                />
              );
            })}
            {after > 0 && <tr aria-hidden="true" style={{ height: after }} />}
          </tbody>
        </table>
        <div ref={cursor} hidden aria-hidden="true" className="pointer-events-none absolute inset-y-0 w-px bg-info/70">
          <span
            ref={cursorTime}
            className="absolute top-1.5 -translate-x-1/2 rounded bg-info-container px-1 text-xs whitespace-nowrap text-info tabular"
          />
        </div>
        <div ref={range} hidden aria-hidden="true" className="pointer-events-none absolute inset-y-0 border-x border-info bg-info/15" />
      </div>
    </>
  );
}

/** A table row's height: rows are one line (`h-9`). */
const rowHeight = 36;
const rowKey = (row: TraceRow) => (row.kind === 'more' ? `more:${row.parentId}` : row.node.nodeId);

/** Whether a row's name, arguments or what it did contains the filter text. */
function matches(node: BrowserTraceNode, tree: TraceTree, query: string) {
  const { title, detail } = operation(node, tree.subagents.get(node.nodeId));
  return [title, detail, node.name, stepOutcome(tree, node)].some((text) => text?.toLowerCase().includes(query));
}

function NodeRow({
  measure,
  index,
  row,
  tree,
  waits,
  indent,
  costs,
  now,
  start,
  axis,
  lines,
  maxInput,
  selected,
  lit,
  dim,
  onToggle,
  onChoose,
}: {
  measure: Ref<HTMLTableRowElement>;
  index: number;
  row: Extract<TraceRow, { kind: 'node' }>;
  tree: TraceTree;
  waits?: Span[];
  indent: number;
  costs: boolean;
  now: number;
  start: number;
  axis: TimeWindow;
  lines: number[];
  maxInput: number;
  selected: boolean;
  lit?: boolean;
  dim: boolean;
  onToggle: (id: string) => void;
  onChoose: (event: MouseEvent | KeyboardEvent, node: string) => void;
}) {
  const { node, level, rules, childCount, expanded } = row;
  const subagent = tree.subagents.get(node.nodeId);
  const { title, detail, search } = operation(node, subagent);
  const outcome = stepOutcome(tree, node);
  const Icon = nodeIcon(node, subagent);
  const agent = node.kind === 'agent' || !!subagent;
  const cell = 'h-9 px-3 py-1.5 whitespace-nowrap @max-lg:px-2';
  return (
    <tr
      ref={measure}
      data-index={index}
      aria-rowindex={index + 2}
      tabIndex={0}
      aria-level={level + 1}
      aria-expanded={childCount > 0 ? expanded : undefined}
      aria-selected={selected}
      data-preview-keep=""
      onClick={(event) => onChoose(event, node.nodeId)}
      onKeyDown={(event) => {
        if (event.target === event.currentTarget) onChoose(event, node.nodeId);
      }}
      className={cn(
        'relative cursor-pointer border-t transition-colors duration-150 ease-out first:border-t-0 hover:bg-accent active:bg-foreground/10',
        'focus-visible:-outline-offset-2',
        (dim || lit === false) && '[&>td]:opacity-40',
        lit && 'bg-info-container/60',
        selected && 'bg-selected shadow-[inset_2px_0_0_var(--primary)] hover:bg-selected',
      )}
    >
      <td className={cn(cell, 'relative')}>
        {rules.map((rule) => (
          <span key={rule} aria-hidden="true" className="absolute inset-y-0 w-px bg-primary/40" style={{ left: 24 + rule * indent }} />
        ))}
        <div className="flex min-w-0 items-center gap-1" style={{ paddingLeft: level * indent }}>
          {childCount > 0 ? (
            <Button
              variant="ghost"
              size="icon-sm"
              className="size-6 shrink-0 text-muted-foreground"
              aria-label={`${expanded ? 'Collapse' : 'Expand'} ${title}`}
              aria-expanded={expanded}
              onClick={() => onToggle(node.nodeId)}
            >
              <ChevronRightIcon className={cn('transition-transform motion-reduce:transition-none', expanded && 'rotate-90')} />
            </Button>
          ) : (
            <span className="w-6 shrink-0" aria-hidden="true" />
          )}
          <Icon className="mr-1 size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
          <span className="shrink-0 font-medium">{title}</span>
          {search ? (
            <span className="min-w-0 truncate text-muted-foreground @max-lg:hidden" title={detail}>
              <span className="font-mono text-code">
                <Highlighted text={search.query} />
              </span>
              {search.within && ` ${search.within}`}
            </span>
          ) : (
            (outcome ?? detail) && (
              <span
                className={cn('min-w-0 truncate text-muted-foreground @max-lg:hidden', !agent && !outcome && 'font-mono text-code')}
                title={outcome ?? detail}
              >
                {outcome ?? detail}
              </span>
            )
          )}
          {childCount > 0 && !expanded && <span className="shrink-0 text-xs text-muted-foreground tabular">{childCount}</span>}
          <span className="ml-auto shrink-0 pl-2">
            <RowStatus node={node} subagent={!!subagent} />
          </span>
        </div>
      </td>
      <td className={cn(cell, 'relative p-0', narrowHidden)}>
        {lines.map((at) => (
          <span
            key={at}
            aria-hidden="true"
            className="absolute inset-y-0 w-px bg-foreground/[0.06]"
            style={{ left: `${((at - axis.from) / (axis.to - axis.from)) * 100}%` }}
          />
        ))}
        <Bar node={node} agent={agent} root={node === tree.root} waits={waits} now={now} start={start} axis={axis} />
      </td>
      <td className={cn(cell, 'text-right tabular @3xl:hidden')}>{formatDuration(spanMs(node.startedAt, node.endedAt, now))}</td>
      <td className={cn(cell, 'text-right tabular text-muted-foreground', narrowHidden)}>
        <Tokens node={node} maxInput={maxInput} />
      </td>
      {costs && (
        <td className={cn(cell, 'text-right tabular', node.totalCost != null && 'text-muted-foreground')}>
          {node.totalCost != null ? (
            <>
              {formatCost(node.totalCost)}
              <span className="@max-lg:sr-only"> total</span>
            </>
          ) : (
            nodeCost(node)
          )}
        </td>
      )}
    </tr>
  );
}

/**
 * A row's status: a tool call's result count, "0 results" as a warning, or its error; other rows show the check icon when completed and
 * their status label otherwise.
 */
function RowStatus({ node, subagent }: { node: BrowserTraceNode; subagent: boolean }) {
  if (node.kind === 'tool' && !subagent) {
    if (node.status === 'failed' && node.errorCode)
      return (
        <Badge variant="danger">
          <XIcon />
          {node.errorCode.replace(/_/g, ' ')}
        </Badge>
      );
    const results = count(node.resultCount);
    if (node.status === 'completed' && results !== undefined)
      return (
        <Badge variant={results === 0 ? 'warning' : 'default'} className="tabular">
          {results} {results === 1 ? 'result' : 'results'}
        </Badge>
      );
  }
  return <StatusText status={node.status} compact />;
}

/** A model call's input and output tokens over a bar of its input against the run's largest, the part read from the cache in green. */
function Tokens({ node, maxInput }: { node: BrowserTraceNode; maxInput: number }) {
  if (node.inputTokens == null && node.outputTokens == null) return node.kind === 'model_call' && node.status !== 'running' ? '—' : null;
  const text = `${formatTokens(node.inputTokens) ?? '—'} / ${formatTokens(node.outputTokens) ?? '—'}`;
  if (node.kind !== 'model_call') return text;
  const input = count(node.inputTokens) ?? 0,
    cached = Math.min(input, count(node.cacheReadTokens) ?? 0);
  return (
    <span
      className="inline-grid justify-items-end gap-0.5"
      title={`${input.toLocaleString('en-US')} input, ${cached.toLocaleString('en-US')} from the cache · ${(count(node.outputTokens) ?? 0).toLocaleString('en-US')} output`}
    >
      <span className="text-foreground">{text}</span>
      <span aria-hidden="true" className="flex h-0.5 w-18 overflow-hidden rounded-full bg-muted">
        <span className="bg-success/70" style={{ width: `${(cached / maxInput) * 100}%` }} />
        <span className={fills.model_call} style={{ width: `${((input - cached) / maxInput) * 100}%` }} />
      </span>
    </span>
  );
}

/** Bar fills by row kind; a failed or interrupted row takes its status colour, and a tool call that returned nothing is amber. */
const fills = { agent: 'bg-primary/60', attempt: 'bg-primary/35', model_call: shareFills.model, tool: shareFills.tools } as const;
const hatched = 'bg-[repeating-linear-gradient(135deg,var(--info)_0_3px,transparent_3px_6px)]';

function fill(node: BrowserTraceNode, agent: boolean) {
  if (node.status === 'failed' || node.status === 'timed_out') return 'bg-danger/70';
  if (node.status === 'interrupted') return 'bg-warning/70';
  if (node.kind === 'wait') return cn(hatched, 'opacity-70');
  if (node.kind === 'tool' && !agent && node.status === 'completed' && count(node.resultCount) === 0) return 'bg-warning/55';
  const kind = agent ? 'agent' : node.kind;
  return kind in fills ? fills[kind as keyof typeof fills] : fills.agent;
}

/**
 * A node's span on the time axis, coloured by its kind, with its duration beside it; an open span ends at now with an open edge, and a
 * wait is hatched. The times an agent waited for results between its attempts are hatched over its bar. The root agent's bar spans the
 * run, so it is drawn thin.
 */
function Bar({
  node,
  agent,
  root,
  waits = [],
  now,
  start,
  axis,
}: {
  node: BrowserTraceNode;
  agent: boolean;
  root: boolean;
  waits?: Span[];
  now: number;
  start: number;
  axis: TimeWindow;
}) {
  const scale = (at: number) => ((at - axis.from) / (axis.to - axis.from)) * 100;
  const place = (from: number, to: number) => {
    const left = Math.min(100, Math.max(0, scale(from)));
    return { left: `${left}%`, width: `max(${Math.max(0, Math.min(100, scale(to)) - left)}%, 2px)` };
  };
  const from = Date.parse(node.startedAt) - start;
  const to = (node.endedAt ? Date.parse(node.endedAt) : now) - start;
  const waited = waits.reduce((total, wait) => total + (wait.end ?? now) - wait.start, 0);
  const label = `Starts at ${formatDuration(from)}, takes ${formatDuration(to - from)}${waited > 0 ? `, waits ${formatDuration(waited)} for results` : ''}`;
  const visible = to >= axis.from && from <= axis.to;
  const left = Math.max(0, scale(from)),
    right = Math.min(100, scale(to));
  // The duration sits after the bar, before it when the bar reaches the right edge, or inside a bar spanning the axis.
  const position =
    right < 86 ? { left: `calc(${right}% + 6px)` } : left > 14 ? { right: `calc(${100 - left}% + 6px)` } : { left: `calc(${left}% + 6px)` };
  return (
    <div className="absolute inset-x-2 inset-y-0 overflow-hidden" title={label}>
      {visible && (
        <>
          <div
            style={place(from, to)}
            className={cn(
              'absolute rounded-sm',
              root ? 'top-[calc(50%+2px)] h-1.5' : 'top-1/2 h-3 -translate-y-1/2',
              fill(node, agent),
              !node.endedAt && 'rounded-r-none border-r-2 border-dashed border-primary',
            )}
          />
          {waits.map((wait) => (
            <div
              key={wait.start}
              style={place(wait.start - start, (wait.end ?? now) - start)}
              className={cn('absolute bg-card', hatched, root ? 'top-[calc(50%+2px)] h-1.5' : 'top-1/2 h-3 -translate-y-1/2')}
            />
          ))}
          <span
            aria-hidden="true"
            style={position}
            className={cn('absolute top-1/2 -translate-y-1/2 text-xs whitespace-nowrap text-muted-foreground tabular', root && '-mt-1.5')}
          >
            {formatDuration(to - from)}
          </span>
        </>
      )}
    </div>
  );
}
