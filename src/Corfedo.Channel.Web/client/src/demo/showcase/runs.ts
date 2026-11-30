import type {
  BrowserAgentRunOutcome,
  BrowserAgentRunsData,
  BrowserAgentRunsResponses,
  BrowserAgentRunTraceData,
  BrowserAgentRunTraceResponses,
  BrowserAgentTraceLevelsData,
  BrowserAgentTraceLevelsResponses,
  BrowserAgentTraceNodeData,
  BrowserAgentTraceNodeResponses,
  BrowserRunSummary,
  BrowserRunTrace,
  BrowserTraceLevel,
  BrowserTraceNodeDetail,
} from '../../api/generated';
import { get, type ExampleRoute } from '../example/client';
import { ago } from './example';

/** A recorded run of the example workspace: its trace, the detail of each node by ID, and when it started relative to the page load. */
export type ExampleRun = { minutesAgo: number; trace: BrowserRunTrace; nodes: Record<string, BrowserTraceNodeDetail> };

const levels: BrowserTraceLevel[] = ['structure', 'content', 'costs'];

/** The example run's times moved so that it started `minutesAgo` before the page load. */
function shifted(run: ExampleRun): ExampleRun {
  const delta = Date.parse(ago(run.minutesAgo)) - Date.parse(run.trace.run.createdAt);
  const move = <T extends string | null | undefined>(value: T) => (value ? new Date(Date.parse(value) + delta).toISOString() : value) as T;
  const { trace } = run;
  return {
    ...run,
    trace: {
      ...trace,
      readAt: ago(0),
      run: { ...trace.run, createdAt: move(trace.run.createdAt), completedAt: move(trace.run.completedAt) },
      nodes: trace.nodes.map((node) => ({ ...node, startedAt: move(node.startedAt), endedAt: move(node.endedAt) })),
    },
    nodes: Object.fromEntries(
      Object.entries(run.nodes).map(([id, detail]) => [
        id,
        { ...detail, entries: detail.entries?.map((entry) => ({ ...entry, createdAt: move(entry.createdAt) })) },
      ]),
    ),
  };
}

/** The generated runs, loaded when the example workspace's runs are first read. */
const runs = async () => (await import('./generated/runs')).exampleRuns.map(shifted).toSorted((a, b) => a.minutesAgo - b.minutesAgo);
const find = async (runId: string) => {
  const run = (await runs()).find((x) => x.trace.run.runId === runId);
  if (!run) throw new Error('This run does not exist in the example workspace.');
  return run;
};

function summary({ trace }: ExampleRun): BrowserRunSummary {
  const { run, nodes } = trace;
  const root = nodes.find((node) => node.kind === 'run');
  return {
    runId: run.runId,
    conversationId: run.conversationId,
    conversationTitle: run.conversationTitle,
    actorId: run.actorId,
    actorName: run.actorName,
    origin: run.origin,
    clientName: run.clientName,
    clientVersion: run.clientVersion,
    profileId: run.profileId,
    profileName: run.profileName,
    model: run.model,
    status: run.status,
    outcome: run.outcome,
    createdAt: run.createdAt,
    completedAt: run.completedAt,
    turn: run.turn,
    question: run.question,
    levels,
    modelCalls: nodes.filter((node) => node.kind === 'model_call').length,
    toolCalls: nodes.filter((node) => node.kind === 'tool').length,
    cost: root?.totalCost ?? run.costCommitted,
  };
}

const limited: BrowserAgentRunOutcome[] = [
  'completed_budget_limited',
  'completed_truncated',
  'completed_deadline_limited',
  'limit_reached',
  'cost_cap_reached',
];
const failed: BrowserAgentRunOutcome[] = ['structured_output_invalid', 'context_exhausted', 'recovery_exhausted', 'failed'];
const outcomeMatches: Record<string, (outcome?: BrowserAgentRunOutcome | null) => boolean> = {
  Running: (outcome) => !outcome,
  Completed: (outcome) => outcome === 'completed',
  Limited: (outcome) => !!outcome && limited.includes(outcome),
  Failed: (outcome) => !!outcome && failed.includes(outcome),
  Cancelled: (outcome) => outcome === 'cancelled',
};

/** The example workspace's AI traces in Settings: administrators see every run's structure, content and costs. */
export const runRoutes = (): ExampleRoute[] => [
  get<BrowserAgentTraceLevelsData, BrowserAgentTraceLevelsResponses>('/web-api/ai/traces/levels', () => ({
    access: { ownRuns: levels, everyRun: levels },
    revision: '3',
    setting: { ownRuns: levels, everyRun: levels, everyRunAvailable: ['structure', 'content', 'system_prompt', 'costs'] },
  })),
  get<BrowserAgentRunsData, BrowserAgentRunsResponses>('/web-api/ai/traces/runs', async ({ query }) => {
    const [actor, origin, outcome, profile, from, to] = [
      query.text('actor'),
      query.text('origin'),
      query.text('outcome'),
      query.text('profile'),
      query.text('from'),
      query.text('to'),
    ];
    const all = await runs();
    const rows = all
      .map(summary)
      .filter(
        (run) =>
          (!actor || run.actorId === actor) &&
          (!origin || run.origin === origin) &&
          (!outcome || outcomeMatches[outcome]?.(run.outcome)) &&
          (!profile || run.profileId === profile) &&
          (!from || run.createdAt >= from) &&
          (!to || run.createdAt < to),
      );
    return { runs: rows, access: { ownRuns: levels, everyRun: levels }, origins: [...new Set(all.map((run) => run.trace.run.origin))] };
  }),
  get<BrowserAgentRunTraceData, BrowserAgentRunTraceResponses>(
    '/web-api/ai/traces/runs/{runId}',
    async ({ path }) => (await find(path.runId)).trace,
  ),
  get<BrowserAgentTraceNodeData, BrowserAgentTraceNodeResponses>(
    '/web-api/ai/traces/runs/{runId}/node',
    async ({ path, query }) => (await find(path.runId)).nodes[query.text('id') ?? ''] ?? { levels, contentNeedsRepositories: false },
  ),
];
