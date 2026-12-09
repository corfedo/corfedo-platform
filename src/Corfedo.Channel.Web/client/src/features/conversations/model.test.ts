import { describe, expect, it } from 'vitest';
import type { BrowserAgentRunOutcome, BrowserConversationEvidence, BrowserConversationRun } from '../../api/generated';
import { BrowserError } from '../../api/http';
import { diagramNodeReference, fileReference, maximumQuoteLength, quoteReference } from '../../components/corfedo/Context';
import {
  activityLabel,
  answerSources,
  callsLine,
  duration,
  attempts,
  evidenceTarget,
  firstLines,
  limitMessage,
  maximumMessageLength,
  outgoing,
  parseCitation,
  presentRun,
  reachedLimit,
  sendBlock,
  sendFailure,
  sourceRows,
  toolLine,
  turns,
} from './model';

const run = (runId: string, createdAt: string): BrowserConversationRun => ({
  runId,
  createdAt,
  status: 'terminal',
  outcome: 'completed',
  lastEventSequence: 1,
  evidence: [],
  tools: [],
  steps: [],
  profileId: 'p1',
  artifacts: [],
});

describe('outgoing', () => {
  it('sends the text as typed and each reference by its typed identity', () => {
    const file = fileReference('github.com/org/repo', 'src/a.ts', [3, 9], '7', 'abcdef0');
    const quote = quoteReference('Retries\r\nthree\u0007times', { runId: 'r1' });
    const sent = outgoing('Why?', [file, quote]);
    expect(sent.text).toBe('Why?');
    expect(sent.contextReferences).toEqual([
      { kind: 'source', repositoryId: '7', revision: 'abcdef0', path: 'src/a.ts', startLine: 3, endLine: 9, label: 'a.ts:3–9' },
      { kind: 'quote', text: 'Retries\nthree times', runId: 'r1', label: 'Retries three times' },
    ]);
  });

  it('bounds quotes and labels and names a diagram node with its diagram', () => {
    const long = quoteReference('x'.repeat(maximumQuoteLength + 50), { messageId: 'm1' });
    expect([long.target.text?.length, long.label.length, long.target.messageId]).toEqual([maximumQuoteLength, 80, 'm1']);
    expect(diagramNodeReference('Diagram', 'Claim\n job', { runId: 'r1' }).target).toEqual({
      kind: 'diagram_node',
      title: 'Diagram',
      label: 'Claim job',
      runId: 'r1',
    });
  });
});

describe('send failures', () => {
  it('returns refused sends to the composer and keeps sends with an unknown outcome', () => {
    expect(sendFailure(new BrowserError(400, 'invalid_argument', 'Bad'))).toBe('refused');
    expect(sendFailure(new BrowserError(409, 'conflict', 'Busy'))).toBe('refused');
    expect(sendFailure(new BrowserError(503, 'unavailable', 'Down'))).toBe('unknown');
    expect(sendFailure(new TypeError('Failed to fetch'))).toBe('unknown');
  });
});

describe('limits', () => {
  const usage = {
    monthStart: '2026-10-01T00:00:00Z',
    resetsAt: '2026-11-01T00:00:00Z',
    amount: '2.5',
    limit: '2',
    tenantLimitReached: false,
  };

  it('finds the reached limit, the workspace limit first', () => {
    expect(reachedLimit(undefined)).toBeUndefined();
    expect(reachedLimit(usage)).toEqual({ scope: 'actor', resetsAt: usage.resetsAt });
    expect(reachedLimit({ ...usage, tenantLimitReached: true })).toEqual({ scope: 'tenant', resetsAt: usage.resetsAt });
    expect(reachedLimit({ ...usage, amount: '1.5' })).toBeUndefined();
    expect(reachedLimit({ ...usage, limit: null })).toBeUndefined();
  });

  it('says whose limit was reached, when it resets and who can raise it', () => {
    expect(limitMessage('actor', usage.resetsAt)).toMatch(
      /^Your monthly AI limit was reached\. It resets on .+; a workspace administrator can raise it\.$/,
    );
    expect(limitMessage('tenant', usage.resetsAt)).toMatch(/^This workspace's monthly AI limit was reached\./);
  });

  it('names the reset date in English', () => {
    expect(limitMessage('actor', '2026-12-15T12:00:00Z')).toContain('resets on December 15;');
  });
});

describe('run presentation', () => {
  it('presents each status of a run in progress', () => {
    expect(presentRun({ status: 'queued' })).toEqual({ phase: 'starting', active: true });
    expect(presentRun({ status: 'running' })).toEqual({ phase: 'running', active: true });
    expect(presentRun({ status: 'running' }, { retrying: true, openWaits: [] })).toEqual({ phase: 'retrying', active: true });
    expect(presentRun({ status: 'cancel_requested' })).toEqual({ phase: 'stopping', active: true });
    expect(presentRun({ status: 'waiting_for_client' })).toEqual({
      phase: 'waiting',
      active: true,
      note: 'Waiting for a client tool in your environment',
    });
    expect(
      presentRun(
        { status: 'running' },
        { openWaits: [{ toolInvocationId: 't', agentInstanceId: 'a', kind: 'client_tool', name: 'run_tests', deadline: '' }] },
      ),
    ).toEqual({ phase: 'waiting', active: true, note: 'Waiting for run_tests in your environment' });
  });

  it.each<[BrowserAgentRunOutcome, string, boolean]>([
    ['completed', 'completed', false],
    ['completed_budget_limited', 'completed', true],
    ['completed_truncated', 'completed', true],
    ['completed_deadline_limited', 'completed', true],
    ['cancelled', 'stopped', false],
    ['limit_reached', 'limit', false],
    ['cost_cap_reached', 'cost-cap', true],
    ['structured_output_invalid', 'failed', true],
    ['context_exhausted', 'failed', true],
    ['recovery_exhausted', 'failed', true],
    ['failed', 'failed', true],
  ])('presents the outcome %s as %s', (outcome, phase, noted) => {
    const presented = presentRun({ status: 'terminal', outcome });
    expect([presented.phase, presented.active, !!presented.note]).toEqual([phase, false, noted]);
  });

  it('names the failure category of a failed run', () => {
    expect(presentRun({ status: 'terminal', outcome: 'failed', failureCategory: 'provider_unavailable' }).note).toBe(
      'The answer failed: provider unavailable.',
    );
  });
});

describe('activity', () => {
  it("groups the timeline into turns by root step: the step's text, then its calls and its subagents' calls", () => {
    const tool = (toolInvocationId: string, stepNumber: number, subagent = false) =>
      ({ toolInvocationId, name: 'search_code', state: 'completed', stepNumber, subagent }) as const;
    const result = turns(
      [
        { stepNumber: 2, text: 'Reading.' },
        { stepNumber: 1, text: 'Looking.' },
        { stepNumber: 3, text: '  ' },
      ],
      [tool('a', 1), tool('b', 1, true), tool('c', 2), tool('d', 4)],
    );
    expect(result.map((turn) => [turn.stepNumber, turn.text, turn.calls.map((call) => call.toolInvocationId)])).toEqual([
      [1, 'Looking.', ['a', 'b']],
      [2, 'Reading.', ['c']],
      [4, undefined, ['d']],
    ]);
  });

  it("names a turn's calls: one call as itself, several by kind in first-use order, a kind in the present tense while one runs", () => {
    const call = (name: string, state: 'started' | 'completed' | 'failed' = 'completed', args: object = {}) => ({
      name,
      state,
      arguments: JSON.stringify(args),
    });
    expect(callsLine([call('read_file', 'completed', { path: 'src/Program.cs' })])).toEqual({ text: 'Read Program.cs' });
    expect(callsLine([call('search_code', 'completed', { query: 'nonce' })])).toEqual({ text: 'Searched code for', query: 'nonce' });
    expect(callsLine([call('read_file'), call('list_tree'), call('read_file', 'started'), call('read_file')])).toEqual({
      text: 'Reading 3 files, listed a directory',
    });
    expect(callsLine([call('search_code'), call('search_code', 'failed'), call('run_tests')])).toEqual({
      text: 'Searched code 2×, used run_tests',
    });
  });

  it("labels the activity row by the run's state, its latest calls or how long it took", () => {
    const turn = (stepNumber: number, calls: { name: string; state: 'started' | 'completed' }[]) => ({
      stepNumber,
      calls: calls.map((call, index) => ({ ...call, toolInvocationId: `${stepNumber}-${index}`, stepNumber, subagent: false })),
    });
    const running = presentRun({ status: 'running' });
    expect(activityLabel(running, [])).toEqual({ text: 'Thinking…', working: true });
    expect(
      activityLabel(running, [
        turn(1, [
          { name: 'search_code', state: 'completed' },
          { name: 'search_code', state: 'completed' },
        ]),
        { stepNumber: 2, calls: [], text: 'Now' },
      ]),
    ).toEqual({ text: 'Searched code 2×', working: true });
    expect(activityLabel(presentRun({ status: 'cancel_requested' }), []).text).toBe('Stopping…');
    expect(activityLabel(presentRun({ status: 'waiting_for_client' }, { openWaits: [] }), []).text).toBe(
      'Waiting for a client tool in your environment',
    );
    expect(activityLabel(presentRun({ status: 'terminal', outcome: 'completed' }), [], 24_400)).toEqual({
      text: 'Thought for 24s',
      working: false,
    });
    expect(duration(125_000)).toBe('2m 5s');
  });

  it('names each call by what it did, in the present tense while it runs', () => {
    const line = (name: string, args: object, state: 'started' | 'completed' = 'completed') =>
      toolLine({ name, state, arguments: JSON.stringify(args) });
    expect(line('search_code', { query: 'token refresh', repositories: ['github.com/corfedo/corfedo-platform'] })).toEqual({
      text: 'Searched corfedo-platform for',
      query: 'token refresh',
    });
    expect(line('search_code', { query: 'x' }, 'started')).toEqual({ text: 'Searching code for', query: 'x' });
    expect(line('search_code', {})).toEqual({ text: 'Searched code' });
    // A query in the search syntax keeps its own phrase quotes; none are added around it.
    expect(line('search_code', { query: '"Shutdown(" OR "RegisterOnShutdown"', repositories: ['github.com/gin-gonic/gin'] })).toEqual({
      text: 'Searched gin for',
      query: '"Shutdown(" OR "RegisterOnShutdown"',
    });
    expect(line('read_file', { repository: 'corfedo/corfedo-platform', path: 'src/Web/Program.cs' }).text).toBe(
      'Read Program.cs in corfedo-platform',
    );
    expect(line('list_tree', { repository: 'corfedo-platform' }).text).toBe('Listed corfedo-platform');
    expect(line('list_tree', { repository: 'corfedo-platform', directory: 'src' }).text).toBe('Listed src in corfedo-platform');
    expect(line('list_repositories', {}).text).toBe('Listed repositories');
    expect(line('list_repositories', { query: 'etcd' }).text).toBe('Listed repositories matching “etcd”');
    expect(line('open_editor', {}, 'started').text).toBe('Using open_editor');
    // Arguments shortened for display keep their string fields up to the cut.
    expect(toolLine({ name: 'read_file', state: 'completed', arguments: '{"path":"src/a…' }).text).toBe('Read a…');
    expect(toolLine({ name: 'read_file', state: 'completed', arguments: '{"start_line":1…' }).text).toBe('Read a file');
  });

  it('shows the latest run of a message and keeps earlier attempts apart', () => {
    const { latest, earlier } = attempts({ runs: [run('b', '2026-10-21T10:00:01Z'), run('a', '2026-10-21T10:00:00Z')] });
    expect([latest?.runId, earlier.map((x) => x.runId)]).toEqual(['b', ['a']]);
    expect(attempts({ runs: [] })).toEqual({ latest: undefined, earlier: [] });
  });
});

describe('send blocking', () => {
  const ready = {
    text: 'Why?',
    sources: { mode: 'all' as const, repositories: [], contexts: [] },
    profile: { chosen: 'p', available: true },
  };

  it('allows a ready message and says why another cannot be sent', () => {
    expect(sendBlock(ready)).toBeUndefined();
    expect(sendBlock({ ...ready, profile: { available: false } })).toBe('Choose a profile to send.');
    expect(sendBlock({ ...ready, profile: { chosen: 'p', available: false } })).toBe(
      'Profile unavailable. Choose another profile to send.',
    );
    expect(sendBlock({ ...ready, profile: { chosen: 'p', available: true, usable: false } })).toBe(
      'This profile is not available right now. Choose another profile to send.',
    );
    expect(sendBlock({ ...ready, sources: { mode: 'only', repositories: [], contexts: [] } })).toBe(
      'Select at least one source, or choose All my sources.',
    );
    expect(sendBlock({ ...ready, sources: { mode: 'only', repositories: [], contexts: [{ name: 'Backend' }] } })).toBeUndefined();
    expect(sendBlock({ ...ready, sources: { mode: 'only', repositories: [{ name: null }], contexts: [] } })).toBe(
      'Remove the sources you no longer have access to.',
    );
    expect(sendBlock({ ...ready, sources: { mode: 'only', repositories: [{ name: 'a' }], contexts: [{ name: null }] } })).toBe(
      'Remove the sources you no longer have access to.',
    );
    expect(sendBlock({ ...ready, text: 'x'.repeat(maximumMessageLength + 1) })).toBe('The message is longer than 100,000 characters.');
  });
});

describe('evidence previews', () => {
  it('opens files with the given lines, directory listings for directories and the repository root, and nothing for a whole repository', () => {
    expect(evidenceTarget({ kind: 'source', repositoryId: '7', path: 'src/claims.rs' }, [40, 58])).toEqual({
      kind: 'source',
      repositoryId: '7',
      path: 'src/claims.rs',
      lines: [40, 58],
    });
    expect(evidenceTarget({ kind: 'source', repositoryId: '7', path: 'src/claims.rs' })).toEqual({
      kind: 'source',
      repositoryId: '7',
      path: 'src/claims.rs',
      lines: undefined,
    });
    expect(evidenceTarget({ kind: 'directory', repositoryId: '7', path: 'src/' }, [1, 2])).toEqual({
      kind: 'directory',
      repositoryId: '7',
      path: 'src',
    });
    expect(evidenceTarget({ kind: 'directory', repositoryId: '7', path: '.', revision: '1f3a9c2e8b' })).toEqual({
      kind: 'directory',
      repositoryId: '7',
      path: '',
      commit: '1f3a9c2e8b',
    });
    expect(evidenceTarget({ kind: 'directory', repositoryId: '7', path: '' })).toEqual({ kind: 'directory', repositoryId: '7', path: '' });
    expect(evidenceTarget({ kind: 'repository', repositoryId: '7', path: null })).toBeUndefined();
    expect(evidenceTarget({ kind: 'source', repositoryId: '7', path: '' })).toBeUndefined();
  });

  it('opens a source at the commit it was read at', () => {
    expect(evidenceTarget({ kind: 'source', repositoryId: '7', path: 'src/claims.rs', revision: '1f3a9c2e8b' }, [40, 58])).toStrictEqual({
      kind: 'source',
      repositoryId: '7',
      path: 'src/claims.rs',
      lines: [40, 58],
      commit: '1f3a9c2e8b',
    });
  });

  it('highlights the first of several ranges', () => {
    expect(
      firstLines([
        { start: '3', end: 9 },
        { start: 20, end: 22 },
      ]),
    ).toEqual([3, 9]);
    expect(firstLines([])).toBeUndefined();
  });
});

describe('citations', () => {
  it('parses a key with optional lines', () => {
    expect(parseCitation('cite:c12')).toEqual({ key: 'c12' });
    expect(parseCitation('cite:c12:40-58')).toEqual({ key: 'c12', lines: [40, 58] });
    expect(parseCitation('cite:c12:7-7')).toEqual({ key: 'c12', lines: [7, 7] });
    expect(parseCitation('cite:c12:7')).toEqual({ key: 'c12', lines: [7, 7] });
  });

  it('rejects malformed targets and reversed or zero lines', () => {
    for (const href of [
      'cite:c0',
      'cite:12',
      'cite:c12:58-40',
      'cite:c12:0-3',
      'cite:c12:0',
      'cite:c12:3-',
      'artifact:c12',
      'cite:c12:1-2:x',
    ])
      expect(parseCitation(href)).toBeUndefined();
  });
});

describe('sources menu', () => {
  const context = (contextId: string, name: string, owner: 'Personal' | 'Workspace') => ({
    contextId,
    name,
    owner,
    revision: '1',
    createdAt: '',
    changedAt: '',
    repositoryCount: 1,
    manageable: owner === 'Personal',
  });
  const contexts = [context('c1', 'Backend', 'Personal'), context('c2', 'Billing', 'Workspace'), context('c3', 'Frontend', 'Workspace')];
  it('lists matching contexts, yours then the workspace’s, before repositories, keeping selected sources outside the results', () => {
    const rows = sourceRows(
      {
        repositories: [{ repositoryId: '9', name: 'github.com/acme/old' }],
        contexts: [
          { contextId: 'c3', name: 'Frontend' },
          { contextId: 'c4', name: null },
        ],
      },
      contexts,
      [{ repositoryId: '7', name: 'github.com/acme/billing' }],
      'b',
    );
    expect(rows.map((row) => [row.kind, row.id, row.name, row.owner])).toEqual([
      ['context', 'c3', 'Frontend', 'Workspace'],
      ['context', 'c4', undefined, undefined],
      ['context', 'c1', 'Backend', 'Personal'],
      ['context', 'c2', 'Billing', 'Workspace'],
      ['repository', '9', 'github.com/acme/old', undefined],
      ['repository', '7', 'github.com/acme/billing', undefined],
    ]);
  });
});

describe('answer sources', () => {
  const item = (
    key: string,
    path: string | null,
    repositoryName: string,
    kind: BrowserConversationEvidence['kind'] = 'source',
  ): BrowserConversationEvidence => ({ key, kind, repositoryId: '1', repositoryName, revision: 'a'.repeat(40), path });

  it('lists cited files in order of first citation, then the other results by repository', () => {
    const earlier = item('c1', 'src/earlier.cs', 'github.com/o/a');
    const evidence = [
      item('c2', 'src/b.cs', 'github.com/o/a'),
      item('c3', 'src/c.cs', 'github.com/o/b'),
      item('c4', 'docs', 'github.com/o/a', 'directory'),
      item('c5', null, 'github.com/o/a', 'repository'),
      item('c6', 'src/d.cs', 'github.com/o/a'),
    ];
    const conversation = new Map([earlier, ...evidence].map((x) => [x.key, x]));
    const sources = answerSources(
      { answer: 'In [c](cite:c3:5-8) and [e](cite:c1), again [c](cite:c3:40-41); unknown [x](cite:c9).', evidence },
      conversation,
    );
    expect(sources.cited.map((x) => [x.evidence.key, x.target.kind === 'source' ? x.target.lines : undefined])).toEqual([
      ['c3', [5, 8]],
      ['c1', undefined],
    ]);
    expect(sources.repositories.map((x) => [x.repository, x.entries.map((y) => y.evidence.key)])).toEqual([
      ['github.com/o/a', ['c2', 'c4', 'c6']],
    ]);
    expect(sources.count).toBe(5);
  });
});
