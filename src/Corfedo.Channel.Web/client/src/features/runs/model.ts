import type {
  BrowserAgentRunOutcome,
  BrowserRunOrigin,
  BrowserTraceAccess,
  BrowserTraceLevel,
  BrowserTraceNode,
  BrowserTraceRun,
  BrowserTraceStatus,
} from '../../api/generated';
import { argumentSummary, codeSearch, parseArguments } from '../ai/toolArguments';
import { toolLabel } from '../ai/tools';

/*
 * Presentation of run lists and traces.
 */

export const hasLevel = (levels: readonly BrowserTraceLevel[] | undefined, level: BrowserTraceLevel) => levels?.includes(level) ?? false;

/** The scopes the actor sees: own runs and every run need Structure on their row. */
export function runScopes(access: BrowserTraceAccess | undefined) {
  return { mine: hasLevel(access?.ownRuns, 'structure'), all: hasLevel(access?.everyRun, 'structure') };
}

/**
 * A run named by its question, with the conversation title and turn as secondary text. The title is left out when it repeats the question:
 * a conversation is titled by its first question's first line, shortened with "…". Without the question (Content of a conversation the
 * viewer owns) the run has no name and the secondary text is the turn alone.
 */
export function runName(run: { question?: string | null; conversationTitle?: string | null; turn: number | string }) {
  const turn = count(run.turn);
  const repeats = (title: string, question: string) =>
    title === question || (title.endsWith('…') && question.startsWith(title.slice(0, -1)));
  const title =
    run.question && run.conversationTitle && !repeats(run.conversationTitle, run.question.trim()) ? run.conversationTitle : undefined;
  return { question: run.question ?? undefined, detail: title ? `${title} · turn ${turn}` : `Turn ${turn}` };
}

/** The first line of a question, shortened to a heading. */
export function headline(question: string) {
  const line = question.trim().split('\n', 1)[0].trim();
  return line.length <= 160 ? line : `${line.slice(0, 159)}…`;
}

export const originLabels: Record<BrowserRunOrigin, string> = {
  Browser: 'Web',
  Api: 'API',
  Mcp: 'MCP',
  Ai: 'AI',
  Integration: 'Integration',
};

export type StatusTone = 'neutral' | 'info' | 'success' | 'warning' | 'danger';
export type StatusView = {
  label: string;
  tone: StatusTone;
  icon: 'queued' | 'running' | 'waiting' | 'done' | 'limited' | 'failed' | 'cancelled' | 'interrupted';
};

const statuses: Record<BrowserTraceStatus, StatusView> = {
  queued: { label: 'Starting', tone: 'neutral', icon: 'queued' },
  running: { label: 'Running', tone: 'info', icon: 'running' },
  waiting: { label: 'Waiting', tone: 'info', icon: 'waiting' },
  completed: { label: 'Completed', tone: 'success', icon: 'done' },
  failed: { label: 'Failed', tone: 'danger', icon: 'failed' },
  cancelled: { label: 'Cancelled', tone: 'neutral', icon: 'cancelled' },
  interrupted: { label: 'Interrupted', tone: 'warning', icon: 'interrupted' },
  timed_out: { label: 'Timed out', tone: 'danger', icon: 'failed' },
};
const limited: BrowserAgentRunOutcome[] = [
  'completed_budget_limited',
  'completed_truncated',
  'completed_deadline_limited',
  'limit_reached',
  'cost_cap_reached',
];

/** A node's or run's status; a run that ended at a budget, time, length or cost limit is Limited. */
export function statusView(status: BrowserTraceStatus, outcome?: BrowserAgentRunOutcome | null): StatusView {
  return outcome && limited.includes(outcome) ? { label: 'Limited', tone: 'warning', icon: 'limited' } : statuses[status];
}

export const isTerminal = (status: BrowserTraceStatus) => !['queued', 'running', 'waiting'].includes(status);

const outcomeNotes: Partial<Record<BrowserAgentRunOutcome, string>> = {
  completed_budget_limited: 'Stopped: the model call budget ran out',
  completed_truncated: 'Stopped: the answer reached its length limit',
  completed_deadline_limited: 'Stopped: the run reached its time limit',
  limit_reached: 'Stopped: a monthly AI limit was reached',
  cost_cap_reached: 'Stopped: the next step could have gone over the cost cap',
  structured_output_invalid: 'Failed: the answer did not match the requested format',
  context_exhausted: 'Failed: the conversation no longer fit in the model’s context',
  recovery_exhausted: 'Failed: the run was interrupted too many times',
};

/** Why a run did not complete normally, in plain words; nothing for a completed or cancelled run. */
export function outcomeNote(outcome: BrowserAgentRunOutcome | null | undefined, failureCategory?: string | null) {
  if (!outcome || outcome === 'completed' || outcome === 'cancelled') return undefined;
  return outcomeNotes[outcome] ?? (failureCategory ? `Failed: ${failureCategory.replace(/_/g, ' ')}` : 'Failed');
}

/**
 * Who cancelled a run and when: "Cancelled by Ada Lovelace at 2:02 PM" once it ended, "Cancel requested by … at …" while it winds down;
 * without a requester the platform cancelled it. Earlier days add the date. Nothing for a run without a cancellation request.
 */
export function cancellationNote(
  run: Pick<BrowserTraceRun, 'outcome' | 'cancellationRequestedAt' | 'cancellationRequestedBy' | 'cancellationRequestedByName'>,
  now = new Date(),
) {
  if (!run.cancellationRequestedAt) return undefined;
  const by = run.cancellationRequestedBy ? ` by ${run.cancellationRequestedByName ?? 'an unnamed account'}` : '';
  return `${run.outcome ? 'Cancelled' : 'Cancel requested'}${by} at ${formatStarted(run.cancellationRequestedAt, now).replace(/^Today /, '')}`;
}

export const count = (value: number | string | null | undefined) => (value == null ? undefined : Number(value));

/** A span in the largest fitting unit: milliseconds, seconds with one decimal, minutes and seconds, or hours and minutes. */
export function formatDuration(milliseconds: number) {
  if (milliseconds < 1_000) return `${Math.max(0, Math.round(milliseconds))} ms`;
  if (milliseconds < 60_000) return `${(milliseconds / 1_000).toFixed(1)} s`;
  const seconds = Math.round(milliseconds / 1_000);
  if (seconds < 3_600) return `${Math.floor(seconds / 60)} min ${seconds % 60} s`;
  return `${Math.floor(seconds / 3_600)} h ${Math.floor((seconds % 3_600) / 60)} min`;
}

/** The time from `start` to `end`, or to `now` while the span is open. */
export const spanMs = (start: string, end: string | null | undefined, now: number) => (end ? Date.parse(end) : now) - Date.parse(start);

export function formatTokens(value: number | string | null | undefined) {
  const tokens = count(value);
  if (tokens === undefined) return undefined;
  if (tokens < 1_000) return String(tokens);
  if (tokens < 1_000_000) return `${(tokens / 1_000).toFixed(1)}k`;
  return `${(tokens / 1_000_000).toFixed(1)}M`;
}

/** An amount in US dollars to the cent; a positive amount below a cent shows as such. */
export function formatCost(value: number | string | null | undefined) {
  const amount = count(value);
  if (amount === undefined) return undefined;
  return amount > 0 && amount < 0.005 ? '<$0.01' : `$${amount.toFixed(2)}`;
}

/** An amount in US dollars with up to six decimals, for details. */
export const exactCost = (value: number | string | null | undefined) => {
  const amount = count(value);
  return amount === undefined ? undefined : `$${amount.toFixed(6).replace(/0{1,4}$/, '')}`;
};

/** A start time: the time of day today, otherwise the date and time. */
export function formatStarted(iso: string, now = new Date()) {
  const value = new Date(iso);
  const time = value.toLocaleTimeString('en-US', { hour: 'numeric', minute: '2-digit' });
  return value.toDateString() === now.toDateString()
    ? `Today ${time}`
    : `${value.toLocaleDateString('en-US', { month: 'short', day: 'numeric', year: value.getFullYear() === now.getFullYear() ? undefined : 'numeric' })}, ${time}`;
}

/** Subtables longer than this show their first rows and "Show 100 more". */
export const pageRows = 100;

/** A span on the run's scale in milliseconds since the epoch; an open span (`end` undefined) lasts until now. */
export type Span = { start: number; end?: number };

export type TraceTree = {
  /** The nodes by ID, with attempt rows replaced by the attempt groups they show. */
  nodes: Map<string, BrowserTraceNode>;
  /** The rows under each node. */
  children: Map<string, BrowserTraceNode[]>;
  /** The root agent, the top row; the run's own figures are in the header. */
  root?: BrowserTraceNode;
  /** The subagent each merged `delegate` row stands for. */
  subagents: Map<string, BrowserTraceNode>;
  /** The times a row's agent waited for results between its attempts. */
  waits: Map<string, Span[]>;
  /** Nodes expanded until the viewer toggles them. */
  expandedByDefault: Set<string>;
};

const sum = (values: (number | string | null | undefined)[]) =>
  values.some((value) => value != null) ? values.reduce<number>((total, value) => total + (count(value) ?? 0), 0) : null;

/**
 * The tree of a trace's nodes, which arrive parents first. The root agent is the top row.
 *
 * An agent continues in a new attempt after it paused to wait for results and after an interruption or failure. Attempts that only continue
 * after a wait form one group with the wait between them; a new group starts after any other ending. Groups are shown as rows ("First
 * attempt", "Retry 1", …) only when an agent has more than one; otherwise the agent's steps are its direct children. A `delegate` call with
 * one subagent is one row whose children are the subagent's. The root agent and its steps start expanded.
 */
export function buildTree(list: readonly BrowserTraceNode[]): TraceTree {
  const nodes = new Map(list.map((node) => [node.nodeId, node]));
  const direct = new Map<string, BrowserTraceNode[]>();
  for (const node of list) if (node.parentId) direct.set(node.parentId, [...(direct.get(node.parentId) ?? []), node]);
  const children = new Map<string, BrowserTraceNode[]>();
  const subagents = new Map<string, BrowserTraceNode>();
  const waits = new Map<string, Span[]>();
  const time = (iso: string | null | undefined) => (iso ? Date.parse(iso) : undefined);
  const addWait = (id: string, span: Span) => waits.set(id, [...(waits.get(id) ?? []), span]);

  // An agent's rows, with its waits recorded on `row`: the agent's own row, or the delegate row standing for it.
  const agentRows = (agent: BrowserTraceNode, row: string): BrowserTraceNode[] => {
    const items = direct.get(agent.nodeId) ?? [];
    const attempts = items.filter((item) => item.kind === 'attempt').sort((a, b) => count(a.attemptNumber)! - count(b.attemptNumber)!);
    const groups: BrowserTraceNode[][] = [];
    attempts.forEach((attempt, index) => {
      if (index === 0 || attempts[index - 1].attemptOutcome !== 'awaiting') groups.push([]);
      groups.at(-1)!.push(attempt);
    });
    const shown = groups.map((group, index) => {
      const first = group[0];
      const last = group.at(-1)!;
      const node: BrowserTraceNode = {
        ...first,
        attemptNumber: index + 1,
        endedAt: last.endedAt,
        status: last.status,
        attemptOutcome: last.attemptOutcome,
        failureCategory: last.failureCategory,
        inputTokens: sum(group.map((x) => x.inputTokens)),
        outputTokens: sum(group.map((x) => x.outputTokens)),
        totalCost: sum(group.map((x) => x.totalCost)),
      };
      nodes.set(node.nodeId, node);
      group.forEach((attempt, position) => {
        if (attempt.attemptOutcome !== 'awaiting' || !attempt.endedAt) return;
        const next = group[position + 1];
        const span = { start: time(attempt.endedAt)!, end: next ? time(next.startedAt) : time(agent.endedAt) };
        addWait(row, span);
        if (groups.length > 1) addWait(node.nodeId, span);
      });
      children.set(
        node.nodeId,
        group.flatMap((attempt) => (direct.get(attempt.nodeId) ?? []).flatMap(rowOf)),
      );
      return node;
    });
    const others = items.filter((item) => item.kind !== 'attempt').flatMap(rowOf);
    return groups.length > 1 ? [...shown, ...others] : [...shown.flatMap((group) => children.get(group.nodeId) ?? []), ...others];
  };

  const rowOf = (node: BrowserTraceNode): BrowserTraceNode[] => {
    const items = direct.get(node.nodeId) ?? [];
    if (node.kind === 'agent') children.set(node.nodeId, agentRows(node, node.nodeId));
    else if (node.kind === 'tool' && node.toolKind === 'delegate' && items.length === 1 && items[0].kind === 'agent') {
      subagents.set(node.nodeId, items[0]);
      children.set(node.nodeId, agentRows(items[0], node.nodeId));
    } else children.set(node.nodeId, items.flatMap(rowOf));
    return [node];
  };

  const run = list.find((node) => node.kind === 'run');
  const root = run && (direct.get(run.nodeId) ?? []).find((node) => node.kind === 'agent');
  const expandedByDefault = new Set<string>();
  if (root) {
    rowOf(root);
    expandedByDefault.add(root.nodeId);
    for (const child of children.get(root.nodeId) ?? []) if (child.kind === 'model_call') expandedByDefault.add(child.nodeId);
  }
  return { nodes, children, root, subagents, waits, expandedByDefault };
}

/** A visible row; `rules` are the levels of the subagent rows it is nested under, which draw a rule over their subtree. */
export type TraceRow =
  | { kind: 'node'; node: BrowserTraceNode; level: number; rules: number[]; childCount: number; expanded: boolean }
  | { kind: 'more'; parentId: string; level: number; remaining: number };

/**
 * The visible rows in tree order. `toggled` holds the nodes whose expansion differs from the default, so the default applies to nodes
 * that appear in a later refresh; `shown` raises the number of rows a subtable shows.
 */
export function visibleRows(tree: TraceTree, toggled: ReadonlySet<string>, shown: ReadonlyMap<string, number>): TraceRow[] {
  const rows: TraceRow[] = [];
  const visit = (node: BrowserTraceNode, level: number, rules: number[]) => {
    const items = tree.children.get(node.nodeId) ?? [];
    const expanded = items.length > 0 && tree.expandedByDefault.has(node.nodeId) !== toggled.has(node.nodeId);
    rows.push({ kind: 'node', node, level, rules, childCount: items.length, expanded });
    if (!expanded) return;
    const limit = shown.get(node.nodeId) ?? pageRows;
    const nested = tree.subagents.has(node.nodeId) ? [...rules, level] : rules;
    for (const child of items.slice(0, limit)) visit(child, level + 1, nested);
    if (items.length > limit) rows.push({ kind: 'more', parentId: node.nodeId, level: level + 1, remaining: items.length - limit });
  };
  if (tree.root) visit(tree.root, 0, []);
  return rows;
}

/** The row each row is shown under. */
export function rowParents(tree: TraceTree) {
  const parents = new Map<string, string>();
  for (const [parent, items] of tree.children) for (const item of items) parents.set(item.nodeId, parent);
  return parents;
}

const waitLabels = { client_tool: 'Wait for the caller’s application', subagent: 'Wait for the subagent' } as const;

/**
 * The operation a row names, with its secondary text; a `delegate` row standing for its subagent is named as the subagent. A code search
 * also gives its query and repositories apart, so the row shows the query in the search syntax.
 */
export function operation(
  node: BrowserTraceNode,
  subagent?: BrowserTraceNode,
): { title: string; detail?: string; search?: { query: string; within?: string } } {
  const args = parseArguments(node.arguments);
  switch (node.kind) {
    case 'run':
      return { title: 'Run' };
    case 'agent':
      return count(node.depth)
        ? { title: 'Subagent', detail: argumentSummary('delegate', args) ?? node.name ?? undefined }
        : { title: 'Agent', detail: node.name ?? undefined };
    case 'attempt':
      return { title: count(node.attemptNumber) === 1 ? 'First attempt' : `Retry ${count(node.attemptNumber)! - 1}` };
    case 'model_call':
      return {
        title: `Step ${count(node.stepNumber)}${node.callKind && node.callKind !== 'normal' ? ` · ${node.callKind}` : ''}`,
        detail: node.status === 'running' ? (node.name ?? undefined) : undefined,
      };
    case 'tool':
      return subagent
        ? { title: 'Subagent', detail: argumentSummary('delegate', args) ?? subagent.name ?? undefined }
        : {
            title: node.name ? toolLabel(node.name) : 'Tool call',
            detail: argumentSummary(node.name, args),
            search: node.name === 'search_code' ? codeSearch(args) : undefined,
          };
    case 'wait':
      return { title: node.waitKind ? waitLabels[node.waitKind] : 'Wait' };
  }
}

/** A row's own cost, or its subtree's total labelled as such; a call in progress shows its estimate. */
export function nodeCost(node: BrowserTraceNode) {
  if (node.totalCost != null) return `${formatCost(node.totalCost)} total`;
  if (node.cost == null) return undefined;
  return node.status === 'running' ? `≈ ${formatCost(node.cost)}` : formatCost(node.cost);
}
