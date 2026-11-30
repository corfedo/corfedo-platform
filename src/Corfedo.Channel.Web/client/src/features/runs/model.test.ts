import { describe, expect, it } from 'vitest';
import type { BrowserTraceNode } from '../../api/generated';
import {
  buildTree,
  formatCost,
  formatDuration,
  headline,
  nodeCost,
  operation,
  originLabels,
  pageRows,
  runName,
  visibleRows,
} from './model';
import { allowedLevel, retentionText, withLevel } from './PrivacyPage';
import { agentRunsSearch, runsQuery, runsSearch, traceSearch } from './url';

const node = (
  nodeId: string,
  parentId: string | null,
  kind: BrowserTraceNode['kind'],
  extra: Partial<BrowserTraceNode> = {},
): BrowserTraceNode => ({ nodeId, parentId, kind, status: 'completed', startedAt: '2026-10-23T10:00:00Z', ...extra });
const ids = (rows: ReturnType<typeof visibleRows>) => rows.map((row) => (row.kind === 'node' ? row.node.nodeId : `more:${row.remaining}`));

describe('trace tree', () => {
  it('starts at the root agent, merges a delegate call with its subagent and expands the root agent and its steps', () => {
    const tree = buildTree([
      node('run', null, 'run'),
      node('agent:a', 'run', 'agent', { depth: 0 }),
      node('attempt:a:1', 'agent:a', 'attempt'),
      node('call:1', 'attempt:a:1', 'model_call'),
      node('tool:1', 'call:1', 'tool', { toolKind: 'delegate' }),
      node('agent:b', 'tool:1', 'agent', { depth: 1 }),
      node('attempt:b:1', 'agent:b', 'attempt'),
      node('call:2', 'attempt:b:1', 'model_call'),
    ]);
    expect(ids(visibleRows(tree, new Set(), new Map()))).toEqual(['agent:a', 'call:1', 'tool:1']);
    expect(ids(visibleRows(tree, new Set(['tool:1']), new Map()))).toEqual(['agent:a', 'call:1', 'tool:1', 'call:2']);
    expect(tree.subagents.get('tool:1')?.nodeId).toBe('agent:b');
  });

  it('joins attempts that continue after a wait and records the wait on the agent', () => {
    const tree = buildTree([
      node('run', null, 'run'),
      node('agent:a', 'run', 'agent', { endedAt: '2026-10-23T10:01:00Z' }),
      node('attempt:a:1', 'agent:a', 'attempt', { attemptOutcome: 'awaiting', endedAt: '2026-10-23T10:00:04Z' }),
      node('call:1', 'attempt:a:1', 'model_call'),
      node('attempt:a:2', 'agent:a', 'attempt', { attemptNumber: 2, startedAt: '2026-10-23T10:00:47Z' }),
      node('call:2', 'attempt:a:2', 'model_call'),
    ]);
    expect(ids(visibleRows(tree, new Set(), new Map()))).toEqual(['agent:a', 'call:1', 'call:2']);
    expect(tree.waits.get('agent:a')).toEqual([{ start: Date.parse('2026-10-23T10:00:04Z'), end: Date.parse('2026-10-23T10:00:47Z') }]);
  });

  it('keeps the wait of an agent still waiting open', () => {
    const tree = buildTree([
      node('run', null, 'run'),
      node('agent:a', 'run', 'agent', { status: 'waiting' }),
      node('attempt:a:1', 'agent:a', 'attempt', { attemptOutcome: 'awaiting', endedAt: '2026-10-23T10:00:04Z' }),
    ]);
    expect(tree.waits.get('agent:a')).toEqual([{ start: Date.parse('2026-10-23T10:00:04Z'), end: undefined }]);
  });

  it('shows the attempts of an agent that recovered as the first attempt and retries, collapsed', () => {
    const tree = buildTree([
      node('run', null, 'run'),
      node('agent:a', 'run', 'agent'),
      node('attempt:a:1', 'agent:a', 'attempt', { attemptNumber: 1, status: 'interrupted', attemptOutcome: 'interrupted' }),
      node('call:1', 'attempt:a:1', 'model_call'),
      node('attempt:a:2', 'agent:a', 'attempt', { attemptNumber: 2 }),
      node('call:2', 'attempt:a:2', 'model_call'),
    ]);
    const rows = visibleRows(tree, new Set(), new Map());
    expect(ids(rows)).toEqual(['agent:a', 'attempt:a:1', 'attempt:a:2']);
    expect(rows.map((row) => row.kind === 'node' && operation(row.node).title)).toEqual(['Agent', 'First attempt', 'Retry 1']);
  });

  it('shows the first 100 rows of a long subtable and more on request', () => {
    const calls = Array.from({ length: 250 }, (_, index) => node(`call:${index}`, 'agent:a', 'model_call'));
    const tree = buildTree([node('run', null, 'run'), node('agent:a', 'run', 'agent'), ...calls]);
    expect(ids(visibleRows(tree, new Set(), new Map())).slice(-2)).toEqual([`call:${pageRows - 1}`, 'more:150']);
    expect(ids(visibleRows(tree, new Set(), new Map([['agent:a', 200]]))).slice(-1)).toEqual(['more:50']);
  });

  it('names steps, tool calls by their main arguments and a subagent by the start of its task, also when its arguments were cut short', () => {
    expect(operation(node('call:1', 'agent:a', 'model_call', { stepNumber: 3, callKind: 'final' })).title).toBe('Step 3 · final');
    expect(
      operation(
        node('tool:1', 'call:1', 'tool', {
          name: 'read_file',
          arguments: '{"repository":"github.com/corfedo/corfedo-platform","path":"src/A.cs"}',
        }),
      ),
    ).toEqual({ title: 'Read files', detail: 'corfedo-platform/src/A.cs' });
    expect(operation(node('tool:1', 'call:1', 'tool', { name: 'open_editor', arguments: '{"file":"a"}' }))).toEqual({
      title: 'open_editor',
      detail: undefined,
    });
    expect(
      operation(
        node('tool:3', 'call:1', 'tool', {
          name: 'search_code',
          arguments: '{"query":"\\"Shutdown(\\" OR graceful","repositories":["github.com/gin-gonic/gin"]}',
        }),
      ),
    ).toEqual({
      title: 'Search code',
      detail: '"Shutdown(" OR graceful in gin',
      search: { query: '"Shutdown(" OR graceful', within: 'in gin' },
    });
    const delegated = node('tool:2', 'call:1', 'tool', {
      name: 'delegate',
      toolKind: 'delegate',
      arguments: '{"task":"Check the \\"writer\\"","mode":"fork"}',
    });
    expect(operation(delegated, node('agent:b', 'tool:2', 'agent', { depth: 1 }))).toEqual({
      title: 'Subagent',
      detail: 'Check the "writer"',
    });
    expect(operation(node('agent:b', 'tool:1', 'agent', { depth: 1, arguments: '{"task":"Check the shard rel…' })).detail).toBe(
      'Check the shard rel…',
    );
  });

  it('labels totals and estimates', () => {
    expect(nodeCost(node('agent:a', 'run', 'agent', { totalCost: 0.42 }))).toBe('$0.42 total');
    expect(nodeCost(node('call:1', 'agent:a', 'model_call', { status: 'running', cost: 0.05 }))).toBe('≈ $0.05');
    expect(formatCost(0.001)).toBe('<$0.01');
    expect([formatDuration(420), formatDuration(4_200), formatDuration(192_000)]).toEqual(['420 ms', '4.2 s', '3 min 12 s']);
  });
});

describe('runs URL', () => {
  const person = '0b7a4c5e-0000-4000-8000-000000000000';

  it('keeps the title search on the own list and maps it to the own scope', () => {
    const search = runsSearch({
      scope: 'all',
      origin: 'mcp',
      outcome: 'limited',
      actor: person,
      q: '  claims ',
      from: '2026-10-01',
      to: 'x',
    });
    expect(search).toEqual({
      origin: 'mcp',
      outcome: 'limited',
      profile: undefined,
      from: '2026-10-01',
      to: undefined,
      cursor: undefined,
      q: 'claims',
    });
    expect(runsQuery('mine', search)).toMatchObject({ scope: 'Mine', origin: 'Mcp', outcome: 'Limited', q: 'claims', actor: undefined });
  });

  it('filters runs started through an integration', () => {
    const search = agentRunsSearch({ origin: 'integration' });
    expect(search.origin).toBe('integration');
    expect(runsQuery('all', search)).toMatchObject({ scope: 'All', origin: 'Integration' });
    expect(originLabels.Integration).toBe('Integration');
  });

  it('keeps the person on the Settings list and maps it to every run without a title search', () => {
    const search = agentRunsSearch({ actor: person, q: 'claims', outcome: 'nope', cursor: 'abc_-1' });
    expect(search).toEqual({
      origin: undefined,
      outcome: undefined,
      profile: undefined,
      from: undefined,
      to: undefined,
      cursor: 'abc_-1',
      actor: person,
    });
    expect(agentRunsSearch({ actor: 'nope' }).actor).toBeUndefined();
    expect(runsQuery('all', { ...search, q: 'claims' })).toMatchObject({ scope: 'All', actor: person, q: undefined, cursor: 'abc_-1' });
    expect(runsQuery('mine', { actor: person }).actor).toBeUndefined();
  });

  it('keeps a valid selected node of a trace', () => {
    expect(traceSearch({ node: 'attempt:0123456789abcdef0123456789abcdef:2' }).node).toBeDefined();
    expect(traceSearch({ node: 'call:x' }).node).toBeUndefined();
  });
});

describe('run names', () => {
  it('names a run by its question with the title and turn, leaving out a title equal to the question', () => {
    expect(runName({ question: 'How is the nonce refreshed?', conversationTitle: 'Explain DPoP', turn: 3 })).toEqual({
      question: 'How is the nonce refreshed?',
      detail: 'Explain DPoP · turn 3',
    });
    expect(runName({ question: 'Explain DPoP', conversationTitle: 'Explain DPoP', turn: '1' })).toEqual({
      question: 'Explain DPoP',
      detail: 'Turn 1',
    });
  });

  it('leaves out a title that is the question shortened, and keeps a title the question only starts with', () => {
    expect(
      runName({ question: 'Use search_code to find where GoogleTokens is defined', conversationTitle: 'Use search_code to find…', turn: 1 })
        .detail,
    ).toBe('Turn 1');
    expect(runName({ question: 'Explain DPoP nonces', conversationTitle: 'Explain DPoP', turn: 2 }).detail).toBe('Explain DPoP · turn 2');
  });

  it('shows the turn alone without the question', () => {
    expect(runName({ question: null, conversationTitle: null, turn: 2 })).toEqual({ question: undefined, detail: 'Turn 2' });
  });

  it('heads a trace with the first line of its question', () => {
    expect(headline('  Why?\nBecause.')).toBe('Why?');
    expect(headline('a'.repeat(200))).toHaveLength(160);
  });
});

describe('agent traces setting', () => {
  it('needs Structure for every other level', () => {
    expect(withLevel([], 'content', true)).toEqual(['structure', 'content']);
    expect(withLevel(['structure', 'content', 'costs'], 'structure', false)).toEqual([]);
    expect(withLevel(['structure', 'costs'], 'costs', false)).toEqual(['structure']);
  });

  it('offers All traces levels only within the ceiling and while the ceiling allows Structure', () => {
    expect(allowedLevel('everyRun', 'costs', ['structure', 'costs'])).toBe(true);
    expect(allowedLevel('everyRun', 'content', ['structure', 'costs'])).toBe(false);
    expect(allowedLevel('everyRun', 'content', ['content', 'costs'])).toBe(false);
    expect(allowedLevel('everyRun', 'system_prompt', ['structure', 'content', 'costs'])).toBe(false);
    expect(allowedLevel('ownRuns', 'system_prompt', [])).toBe(true);
  });
});

describe('audit log retention', () => {
  it('shows the installation retention in whole days, or no limit', () => {
    expect(retentionText({ retention: '30.00:00:00' })).toBe('30 days, set for this installation');
    expect(retentionText({ retention: '1.00:00:00' })).toBe('1 day, set for this installation');
    expect(retentionText({ retention: null })).toBe('No limit, set for this installation');
  });
});
