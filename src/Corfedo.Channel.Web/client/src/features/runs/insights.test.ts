import { describe, expect, it } from 'vitest';
import type { BrowserTraceNode } from '../../api/generated';
import { findings, stepOutcome, timeSplit, totals } from './insights';
import { buildTree } from './model';
import { tickLabel, ticks } from './TracePage';

const start = Date.parse('2026-11-05T10:00:00Z');
const at = (ms: number) => new Date(start + ms).toISOString();
const node = (
  nodeId: string,
  parentId: string | null,
  kind: BrowserTraceNode['kind'],
  from: number,
  to: number,
  extra: Partial<BrowserTraceNode> = {},
): BrowserTraceNode => ({ nodeId, parentId, kind, status: 'completed', startedAt: at(from), endedAt: at(to), ...extra });

/** A run whose agent searched four times without results, after list_repositories found none, and then answered. */
function emptyScope() {
  const nodes = [
    node('run', null, 'run', 0, 9_900),
    node('agent', 'run', 'agent', 0, 9_900, { depth: 0 }),
    node('attempt', 'agent', 'attempt', 0, 9_900),
  ];
  const steps = [
    [0, 1_800, 7_012],
    [1_860, 3_860, 7_104],
    [3_870, 5_870, 7_211],
    [5_880, 7_780, 7_390],
    [7_800, 9_900, 7_502],
  ];
  steps.forEach(([from, to, input], index) =>
    nodes.push(
      node(`call:${index + 1}`, 'attempt', 'model_call', from, to, {
        stepNumber: index + 1,
        inputTokens: input,
        outputTokens: 100,
        cacheReadTokens: 0,
        callKind: index === 4 ? 'final' : 'normal',
      }),
    ),
  );
  nodes.push(
    node('tool:1', 'call:1', 'tool', 1_800, 1_852, { name: 'search_code', toolKind: 'core', resultCount: 0 }),
    node('tool:2', 'call:2', 'tool', 3_862, 3_869, { name: 'search_code', toolKind: 'core', resultCount: 0 }),
    node('tool:3', 'call:3', 'tool', 5_872, 5_879, { name: 'search_code', toolKind: 'core', resultCount: 0 }),
    node('tool:4', 'call:4', 'tool', 7_782, 7_791, { name: 'list_repositories', toolKind: 'core', resultCount: 0 }),
    node('tool:5', 'call:4', 'tool', 7_783, 7_790, { name: 'search_code', toolKind: 'core', resultCount: 0 }),
  );
  return buildTree(nodes);
}

/** A run interrupted in its third step that delegated once, read one file twice, failed one read and recovered. */
function recovered() {
  return buildTree([
    node('run', null, 'run', 0, 48_000),
    node('agent', 'run', 'agent', 0, 48_000, { depth: 0 }),
    node('attempt:1', 'agent', 'attempt', 0, 14_200, { attemptNumber: 1, status: 'interrupted', attemptOutcome: 'interrupted' }),
    node('call:1', 'attempt:1', 'model_call', 0, 2_100, { stepNumber: 1, inputTokens: 6_300, outputTokens: 180, cacheReadTokens: 0 }),
    node('tool:1', 'call:1', 'tool', 2_110, 2_240, {
      name: 'read_file',
      toolKind: 'core',
      status: 'failed',
      errorCode: 'not_found',
      arguments: '{"repository":"corfedo-work","path":"src/worker/lease.rs"}',
    }),
    node('call:2', 'attempt:1', 'model_call', 2_600, 5_400, {
      stepNumber: 2,
      inputTokens: 11_800,
      outputTokens: 240,
      cacheReadTokens: 6_100,
    }),
    node('tool:2', 'call:2', 'tool', 5_420, 13_800, { name: 'delegate', toolKind: 'delegate' }),
    node('sub', 'tool:2', 'agent', 5_420, 13_800, { depth: 1 }),
    node('sub:attempt', 'sub', 'attempt', 5_420, 13_800),
    node('sub:call', 'sub:attempt', 'model_call', 5_420, 13_800, { stepNumber: 1, inputTokens: 4_200, outputTokens: 150 }),
    node('call:3x', 'attempt:1', 'model_call', 13_850, 14_200, { stepNumber: 3, status: 'interrupted' }),
    node('attempt:2', 'agent', 'attempt', 16_800, 48_000, { attemptNumber: 2 }),
    node('call:3', 'attempt:2', 'model_call', 16_800, 21_500, {
      stepNumber: 3,
      inputTokens: 24_300,
      outputTokens: 320,
      cacheReadTokens: 18_000,
    }),
    node('tool:3', 'call:3', 'tool', 21_510, 21_620, {
      name: 'read_file',
      toolKind: 'core',
      resultCount: 1,
      arguments: '{"path":"src/store/release.rs"}',
    }),
    node('tool:4', 'call:3', 'tool', 21_512, 21_600, {
      name: 'read_file',
      toolKind: 'core',
      resultCount: 1,
      arguments: '{"path":"src/store/release.rs"}',
    }),
    node('call:4', 'attempt:2', 'model_call', 22_000, 48_000, {
      stepNumber: 4,
      callKind: 'final',
      inputTokens: 27_900,
      outputTokens: 1_840,
      cacheReadTokens: 23_500,
    }),
  ]);
}

describe('trace summary', () => {
  it('counts model calls, tool calls, empty and failed results, subagents and tokens over every agent', () => {
    expect(totals(recovered())).toEqual({
      modelCalls: 6,
      toolCalls: 3,
      subagents: 1,
      emptyToolCalls: 0,
      failedToolCalls: 1,
      inputTokens: 74_500,
      outputTokens: 2_730,
      cachedTokens: 47_600,
    });
  });

  it('splits the run by what the root agent was doing, with subagents before tools and tools before the model', () => {
    const split = timeSplit(recovered(), start, start + 48_000, start + 48_000);
    expect(split.subagents).toBe(8_380);
    expect(split.tools).toBe(130 + 110);
    expect(split.model).toBe(2_100 + 2_800 + 350 + 4_700 + 26_000);
    expect(split.model + split.tools + split.subagents + split.waiting + split.other).toBe(48_000);
  });

  it('counts an open span until now', () => {
    const tree = buildTree([
      node('run', null, 'run', 0, 0),
      node('agent', 'run', 'agent', 0, 0, { depth: 0, endedAt: null, status: 'running' }),
      node('call:1', 'agent', 'model_call', 1_000, 0, { endedAt: null, status: 'running' }),
    ]);
    expect(timeSplit(tree, start, start + 5_000, start + 5_000)).toEqual({
      model: 4_000,
      tools: 0,
      subagents: 0,
      waiting: 0,
      other: 1_000,
    });
  });
});

describe('trace findings', () => {
  it('names an empty repository scope as the cause of searches that found nothing', () => {
    const list = findings(emptyScope(), start, start + 9_900, start + 9_900);
    expect(list.map((item) => [item.severity, item.title, item.impact])).toEqual([
      ['warning', 'No repositories to search', '5 of 5 calls'],
      ['insight', 'Input grew from 7.0k to 7.5k tokens', '36.2k uncached'],
    ]);
    expect(list[0].text).toBe('list_repositories returned none, and 4 of 4 search_code calls came back empty');
    expect(list[0].nodes).toEqual(['tool:1', 'tool:2', 'tool:3', 'tool:4', 'tool:5']);
  });

  it('reports failed tools first, then the recovery, then repeated calls, a slow step and cache use', () => {
    const list = findings(recovered(), start, start + 48_000, start + 48_000);
    expect(list.map((item) => [item.severity, item.title, item.impact])).toEqual([
      ['error', '1 tool call failed', '1 call'],
      ['warning', 'Interrupted once and recovered', '2.6 s lost'],
      ['insight', 'Read files: 2 calls with the same arguments', '2 calls'],
      ['insight', 'Step 4 · final took 54 % of the run', '26.0 s'],
      ['insight', 'Input grew from 6.3k to 27.9k tokens', '64 % cached'],
    ]);
    expect(list[0].text).toBe('Read files corfedo-work/src/worker/lease.rs: not found');
    expect(list[1].nodes).toEqual(['attempt:1', 'call:3x']);
  });

  it('compares no arguments without Content', () => {
    const tree = buildTree([
      node('run', null, 'run', 0, 1_000),
      node('agent', 'run', 'agent', 0, 1_000, { depth: 0 }),
      node('call:1', 'agent', 'model_call', 0, 500, { stepNumber: 1 }),
      node('tool:1', 'call:1', 'tool', 500, 600, { name: 'read_file', toolKind: 'core', resultCount: 1 }),
      node('tool:2', 'call:1', 'tool', 500, 600, { name: 'read_file', toolKind: 'core', resultCount: 1 }),
    ]);
    expect(findings(tree, start, start + 1_000, start + 1_000)).toEqual([]);
  });
});

describe('trace rows', () => {
  it('names what a completed step did', () => {
    const tree = recovered();
    expect(stepOutcome(tree, tree.nodes.get('call:2')!)).toBe('→ Delegate to subagents');
    expect(stepOutcome(tree, tree.nodes.get('call:3')!)).toBe('→ Read files ×2');
    expect(stepOutcome(tree, tree.nodes.get('call:4')!)).toBe('→ answer');
    expect(stepOutcome(tree, tree.nodes.get('call:3x')!)).toBeUndefined();
  });

  it('places at most eight axis lines on round times', () => {
    expect(ticks(0, 9_900)).toEqual([0, 2_000, 4_000, 6_000, 8_000]);
    expect(ticks(930, 15_300)).toEqual([2_000, 4_000, 6_000, 8_000, 10_000, 12_000, 14_000]);
  });

  it('labels axis lines in whole units', () => {
    expect([0, 500, 2_000, 60_000, 80_000, 1_500].map(tickLabel)).toEqual(['0', '500 ms', '2 s', '1 min', '1 min 20 s', '1.5 s']);
  });
});
