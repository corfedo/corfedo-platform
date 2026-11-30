import type { BrowserTraceNode } from '../../api/generated';
import { toolLabel } from '../ai/tools';
import { count, formatDuration, formatTokens, operation, type TraceTree } from './model';

/*
 * A trace's summary and findings, derived from its structure.
 */

/** A row of the tree with the depth of subagents it is nested in. */
type Placed = { node: BrowserTraceNode; inSubagent: boolean; parent?: string };

/** Every row of the tree in tree order, below the root agent. */
function placed(tree: TraceTree): Placed[] {
  const rows: Placed[] = [];
  const visit = (node: BrowserTraceNode, inSubagent: boolean) => {
    for (const child of tree.children.get(node.nodeId) ?? []) {
      rows.push({ node: child, inSubagent, parent: node.nodeId });
      visit(child, inSubagent || tree.subagents.has(child.nodeId));
    }
  };
  if (tree.root) visit(tree.root, false);
  return rows;
}

const isToolCall = (tree: TraceTree, node: BrowserTraceNode) => node.kind === 'tool' && !tree.subagents.has(node.nodeId);
const time = (iso: string | null | undefined, now: number) => (iso ? Date.parse(iso) : now);
const plural = (value: number, one: string, many = `${one}s`) => `${value} ${value === 1 ? one : many}`;

export type TraceTotals = {
  modelCalls: number;
  toolCalls: number;
  subagents: number;
  emptyToolCalls: number;
  failedToolCalls: number;
  inputTokens: number | null;
  outputTokens: number | null;
  cachedTokens: number;
};

/** The run's counts: model calls, tool calls and their outcomes, subagents and tokens, over every agent of the run. */
export function totals(tree: TraceTree): TraceTotals {
  const rows = placed(tree).map((row) => row.node);
  const calls = rows.filter((node) => node.kind === 'model_call');
  const tools = rows.filter((node) => isToolCall(tree, node));
  const sum = (pick: (node: BrowserTraceNode) => number | string | null | undefined) =>
    calls.some((node) => pick(node) != null) ? calls.reduce((total, node) => total + (count(pick(node)) ?? 0), 0) : null;
  return {
    modelCalls: calls.length,
    toolCalls: tools.length,
    subagents: tree.subagents.size,
    emptyToolCalls: tools.filter((node) => node.status === 'completed' && count(node.resultCount) === 0).length,
    failedToolCalls: tools.filter((node) => node.status === 'failed' || node.status === 'timed_out').length,
    inputTokens: sum((node) => node.inputTokens),
    outputTokens: sum((node) => node.outputTokens),
    cachedTokens: sum((node) => node.cacheReadTokens) ?? 0,
  };
}

export type TimeShare = 'model' | 'tools' | 'subagents' | 'waiting' | 'other';
export type TimeSplit = Record<TimeShare, number>;

/**
 * The run's wall time by what the root agent was doing: running subagents, waiting for tool calls, waiting for the model, waiting for
 * results, or none of these (recovery between attempts and overhead). Where spans overlap, the earlier kind in that order counts.
 */
export function timeSplit(tree: TraceTree, start: number, end: number, now: number): TimeSplit {
  const spans: [TimeShare, number, number][] = [];
  const order: TimeShare[] = ['subagents', 'tools', 'model', 'waiting'];
  const visit = (node: BrowserTraceNode) => {
    for (const child of tree.children.get(node.nodeId) ?? []) {
      const from = time(child.startedAt, now),
        to = time(child.endedAt, now);
      if (tree.subagents.has(child.nodeId)) {
        spans.push(['subagents', from, to]);
        continue;
      }
      if (child.kind === 'tool') spans.push(['tools', from, to]);
      else if (child.kind === 'model_call') spans.push(['model', from, to]);
      else if (child.kind === 'wait') spans.push(['waiting', from, to]);
      visit(child);
    }
  };
  if (tree.root) {
    visit(tree.root);
    for (const wait of tree.waits.get(tree.root.nodeId) ?? []) spans.push(['waiting', wait.start, wait.end ?? now]);
  }
  // A sweep over the span edges keeps, per kind, how many spans are open.
  const edges = spans
    .flatMap(([share, from, to]) => {
      const a = Math.max(start, from),
        b = Math.min(end, to);
      return b > a
        ? [
            { at: a, share, open: 1 },
            { at: b, share, open: -1 },
          ]
        : [];
    })
    .sort((x, y) => x.at - y.at);
  const split: TimeSplit = { model: 0, tools: 0, subagents: 0, waiting: 0, other: 0 };
  const open: Record<TimeShare, number> = { model: 0, tools: 0, subagents: 0, waiting: 0, other: 0 };
  let at = start;
  for (const edge of edges) {
    split[order.find((share) => open[share] > 0) ?? 'other'] += edge.at - at;
    open[edge.share] += edge.open;
    at = edge.at;
  }
  split.other += Math.max(0, end - at);
  return split;
}

export type FindingSeverity = 'error' | 'warning' | 'insight';
export type Finding = {
  key: string;
  severity: FindingSeverity;
  category: 'Tools' | 'Model' | 'Reliability' | 'Latency' | 'Tokens';
  title: string;
  text: string;
  impact: string;
  /** The rows the finding is about. */
  nodes: string[];
};

const severities: FindingSeverity[] = ['error', 'warning', 'insight'];
/** A step longer than this share of the run is reported. */
const slowShare = 0.35;

/**
 * What stands out in a run: tool calls that failed or returned nothing, model calls that failed, interruptions the run recovered from,
 * repeated tool calls within one step, one step taking most of the run, and how the input grew and how much of it came from the cache.
 * Errors come first, then warnings, then insights.
 */
export function findings(tree: TraceTree, start: number, end: number, now: number): Finding[] {
  const rows = placed(tree);
  const out: Finding[] = [];
  const tools = rows.filter((row) => isToolCall(tree, row.node)).map((row) => row.node);
  const calls = rows.filter((row) => row.node.kind === 'model_call');
  const duration = Math.max(1, end - start);
  const span = (node: BrowserTraceNode) => time(node.endedAt, now) - time(node.startedAt, now);
  const step = (node: BrowserTraceNode) => operation(node).title;

  const failed = tools.filter((node) => node.status === 'failed' || node.status === 'timed_out');
  if (failed.length)
    out.push({
      key: 'tools-failed',
      severity: 'error',
      category: 'Tools',
      title: `${plural(failed.length, 'tool call')} failed`,
      text: failed
        .map((node) => {
          const { title, detail } = operation(node);
          const reason = node.status === 'timed_out' ? 'timed out' : (node.errorCode?.replace(/_/g, ' ') ?? 'failed');
          return `${[title, detail].filter(Boolean).join(' ')}: ${reason}`;
        })
        .join('; '),
      impact: plural(failed.length, 'call'),
      nodes: failed.map((node) => node.nodeId),
    });

  const failedCalls = calls.map((row) => row.node).filter((node) => node.status === 'failed' || node.status === 'timed_out');
  if (failedCalls.length)
    out.push({
      key: 'model-failed',
      severity: 'error',
      category: 'Model',
      title: `${plural(failedCalls.length, 'model call')} failed`,
      text: failedCalls
        .map(
          (node) => `${step(node)}: ${node.status === 'timed_out' ? 'timed out' : (node.failureCategory?.replace(/_/g, ' ') ?? 'failed')}`,
        )
        .join('; '),
      impact: plural(failedCalls.length, 'call'),
      nodes: failedCalls.map((node) => node.nodeId),
    });

  const empty = tools.filter((node) => node.status === 'completed' && count(node.resultCount) === 0);
  if (empty.length) {
    const names = [...new Set(empty.map((node) => node.name ?? 'tool'))];
    const of = (name: string) =>
      [empty.filter((node) => node.name === name).length, tools.filter((node) => node.name === name).length] as const;
    const searches = of('search_code');
    // Nothing to search explains every empty search: the run's scope held no repositories.
    const noRepositories = names.includes('list_repositories') && searches[1] > 0 && searches[0] === searches[1];
    out.push({
      key: 'tools-empty',
      severity: 'warning',
      category: 'Tools',
      title: noRepositories ? 'No repositories to search' : `${plural(empty.length, 'tool call')} returned nothing`,
      text: noRepositories
        ? `list_repositories returned none, and ${searches[0]} of ${searches[1]} search_code calls came back empty`
        : names.map((name) => `${of(name)[0]} of ${of(name)[1]} ${name}`).join(', '),
      impact: `${empty.length} of ${plural(tools.length, 'call')}`,
      nodes: empty.map((node) => node.nodeId),
    });
  }

  // Attempt rows exist only for agents that were interrupted or failed and recovered.
  const attempts = rows.filter((row) => row.node.kind === 'attempt');
  const recovered = attempts.filter((row, index) => row.node.status !== 'completed' && attempts[index + 1]?.parent === row.parent);
  if (recovered.length) {
    const lost = recovered.reduce((total, row) => {
      const next = attempts[attempts.indexOf(row) + 1].node;
      return total + Math.max(0, time(next.startedAt, now) - time(row.node.endedAt, now));
    }, 0);
    const repeated = calls.map((row) => row.node).filter((node) => node.status === 'interrupted');
    out.push({
      key: 'recovered',
      severity: 'warning',
      category: 'Reliability',
      title: recovered.length === 1 ? 'Interrupted once and recovered' : `Interrupted ${recovered.length} times and recovered`,
      text: [
        repeated.length && `${repeated.map(step).join(', ')} ${repeated.length === 1 ? 'was' : 'were'} repeated`,
        `${formatDuration(lost)} spent recovering`,
      ]
        .filter(Boolean)
        .join('; '),
      impact: `${formatDuration(lost)} lost`,
      nodes: [...recovered.map((row) => row.node.nodeId), ...repeated.map((node) => node.nodeId)],
    });
  }

  // Tool calls of one step with the same tool and arguments; arguments are Content, so without it nothing is compared.
  const groups = new Map<string, BrowserTraceNode[]>();
  for (const row of rows)
    if (isToolCall(tree, row.node) && row.node.arguments != null) {
      const key = `${row.parent}\n${row.node.name}\n${row.node.arguments}`;
      groups.set(key, [...(groups.get(key) ?? []), row.node]);
    }
  for (const group of groups.values())
    if (group.length > 1) {
      const { title, detail } = operation(group[0]);
      out.push({
        key: `repeated:${group[0].nodeId}`,
        severity: 'insight',
        category: 'Tools',
        title: `${title}: ${group.length} calls with the same arguments`,
        text: `${detail ?? title} in one step`,
        impact: plural(group.length, 'call'),
        nodes: group.map((node) => node.nodeId),
      });
    }

  const slowest = calls
    .map((row) => row.node)
    .filter((node) => node.endedAt)
    .sort((a, b) => span(b) - span(a))[0];
  if (calls.length > 1 && slowest && span(slowest) / duration >= slowShare) {
    const tokens = formatTokens(slowest.outputTokens);
    out.push({
      key: 'slow-step',
      severity: 'insight',
      category: 'Latency',
      title: `${step(slowest)} took ${Math.round((span(slowest) / duration) * 100)} % of the run`,
      text: tokens ? `${formatDuration(span(slowest))} writing ${tokens} output tokens` : formatDuration(span(slowest)),
      impact: formatDuration(span(slowest)),
      nodes: [slowest.nodeId],
    });
  }

  const own = calls.filter((row) => !row.inSubagent && row.node.inputTokens != null).map((row) => row.node);
  const all = totals(tree);
  if (own.length > 1 && all.inputTokens) {
    const first = count(own[0].inputTokens)!,
      last = count(own.at(-1)!.inputTokens)!;
    const share = Math.round((all.cachedTokens / all.inputTokens) * 100);
    out.push({
      key: 'tokens',
      severity: 'insight',
      category: 'Tokens',
      title:
        last > first
          ? `Input grew from ${formatTokens(first)} to ${formatTokens(last)} tokens`
          : `${plural(own.length, 'model call')} read ${formatTokens(all.inputTokens)} input tokens`,
      text: all.cachedTokens
        ? `${share} % of input tokens were read from the cache`
        : `No cache reads: all ${formatTokens(all.inputTokens)} input tokens were sent at full price`,
      impact: all.cachedTokens ? `${share} % cached` : `${formatTokens(all.inputTokens)} uncached`,
      nodes: own.map((node) => node.nodeId),
    });
  }
  return out.sort((a, b) => severities.indexOf(a.severity) - severities.indexOf(b.severity));
}

/** What a step did, from its structure: the tools it called with their counts, or that it answered. */
export function stepOutcome(tree: TraceTree, node: BrowserTraceNode): string | undefined {
  if (node.kind !== 'model_call' || node.status !== 'completed') return undefined;
  const items = (tree.children.get(node.nodeId) ?? []).filter((child) => child.kind === 'tool');
  if (!items.length) return '→ answer';
  const counts = new Map<string, number>();
  for (const child of items) {
    const name = tree.subagents.has(child.nodeId) ? 'delegate' : (child.name ?? 'tool');
    counts.set(name, (counts.get(name) ?? 0) + 1);
  }
  return `→ ${[...counts].map(([name, calls]) => (calls > 1 ? `${toolLabel(name)} ×${calls}` : toolLabel(name))).join(', ')}`;
}
