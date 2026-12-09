import type {
  BrowserAgentRunOpenWait,
  BrowserAgentRunOutcome,
  BrowserAgentRunStatus,
  BrowserAiContextReference,
  BrowserAiLimit,
  BrowserAiUsage,
  BrowserConversationEvidence,
  BrowserContextOwner,
  BrowserContextSummary,
  BrowserConversationMessage,
  BrowserConversationRun,
  BrowserRunStepText,
  BrowserRunTool,
} from '../../api/generated';
import { BrowserError } from '../../api/http';
import type { ContextReference } from '../../components/corfedo/Context';
import { parseArguments, quoted, shortName } from '../ai/toolArguments';
import { isCoreTool, type CoreToolName } from '../ai/tools';
import { previewToken, type PreviewTarget } from '../search/url';

/** The largest message the AI API accepts (`StartAgentRunRequest.MaximumTextLength`). */
export const maximumMessageLength = 100_000;
/** Pasted text above this length stays in the prompt with a notice about its size. */
export const largePaste = 20_000;

/** What a send carries: the text as typed and each reference's typed identity, which the backend renders for the agent. */
export function outgoing(text: string, references: ContextReference[]): { text: string; contextReferences: BrowserAiContextReference[] } {
  return { text, contextReferences: references.map((reference) => reference.target) };
}

/**
 * How a failed send is resolved. A refusal (a 4xx answer) stored nothing, so the message returns to the composer. Without an answer, or
 * with a server error, the message may have been stored: it stays as sent and Retry resends it with the same client message ID, which
 * returns the stored message and run instead of creating another.
 */
export function sendFailure(error: unknown): 'refused' | 'unknown' {
  return error instanceof BrowserError && error.status >= 400 && error.status < 500 ? 'refused' : 'unknown';
}

const date = (value: string) => new Date(value).toLocaleDateString('en-US', { month: 'long', day: 'numeric' });

/** Why a start or retry was refused for a conversation that continues where it started. */
export const otherSource = 'This conversation continues where it started.';

/** Where a read-only conversation continues, shown in place of the composer. */
export const startedElsewhere = {
  Slack: 'Started in Slack. Continue there.',
  Teams: 'Started in Teams. Continue there.',
  Api: 'Started through the API. Continue it there.',
} as const;

/** Why a start or retry was refused while an answer of the conversation is in progress. */
export const conversationBusy = 'An answer is still in progress. Send again when it finishes.';

/** Why a start or retry was refused without a profile: none was chosen and the workspace has no default. */
export const noProfile = (action: 'send' | 'retry') => `Choose a profile to ${action}.`;

/** Why a start or a retry was refused for a profile that was deleted or is no longer available to the user. */
export const profileUnavailable = (action: 'send' | 'retry') => `Profile unavailable. Choose another profile to ${action}.`;

/** The composer's message for a limit that refused a start, or the run's note when a run stopped at it. */
export function limitMessage(scope: BrowserAiLimit['scope'], resetsAt: string) {
  return scope === 'tenant'
    ? `This workspace's monthly AI limit was reached. It resets on ${date(resetsAt)}; a workspace administrator can raise it.`
    : `Your monthly AI limit was reached. It resets on ${date(resetsAt)}; a workspace administrator can raise it.`;
}

/** The limit the actor's usage shows as reached, if any; the tenant's limit takes precedence. */
export function reachedLimit(usage: BrowserAiUsage | undefined): BrowserAiLimit | undefined {
  if (!usage) return undefined;
  if (usage.tenantLimitReached) return { scope: 'tenant', resetsAt: usage.resetsAt };
  return usage.limit != null && Number(usage.amount) >= Number(usage.limit) ? { scope: 'actor', resetsAt: usage.resetsAt } : undefined;
}

export type RunPhase =
  'starting' | 'running' | 'waiting' | 'retrying' | 'stopping' | 'stopped' | 'completed' | 'failed' | 'limit' | 'cost-cap';

/** A run as the transcript presents it. */
export type RunPresentation = { phase: RunPhase; note?: string; active: boolean };

const notes: Partial<Record<BrowserAgentRunOutcome, string>> = {
  completed_budget_limited: 'The call budget ran out, so this answer uses what was gathered.',
  completed_truncated: 'The answer was cut at the output limit.',
  completed_deadline_limited: 'The run reached its deadline, so this answer uses what was gathered.',
  structured_output_invalid: 'The answer did not match the requested structure.',
  context_exhausted: 'The conversation no longer fits in the model’s context.',
  recovery_exhausted: 'The answer was interrupted too many times.',
};

/** The presentation of a run from its status and outcome, and from its live watch while one is open. */
export function presentRun(
  run: { status: BrowserAgentRunStatus; outcome?: BrowserAgentRunOutcome | null; failureCategory?: string | null },
  live?: { retrying?: boolean; openWaits: BrowserAgentRunOpenWait[] },
): RunPresentation {
  const { status, outcome, failureCategory } = run;
  if (status !== 'terminal' || !outcome) {
    if (status === 'cancel_requested') return { phase: 'stopping', active: true };
    if (status === 'queued') return { phase: 'starting', active: true };
    const client = live?.openWaits.find((wait) => wait.kind === 'client_tool');
    if (status === 'waiting_for_client' || client)
      return { phase: 'waiting', active: true, note: `Waiting for ${client?.name ?? 'a client tool'} in your environment` };
    return { phase: live?.retrying ? 'retrying' : 'running', active: true };
  }
  switch (outcome) {
    case 'completed':
      return { phase: 'completed', active: false };
    case 'completed_budget_limited':
    case 'completed_truncated':
    case 'completed_deadline_limited':
      return { phase: 'completed', active: false, note: notes[outcome] };
    case 'cancelled':
      return { phase: 'stopped', active: false };
    case 'limit_reached':
      return { phase: 'limit', active: false };
    case 'cost_cap_reached':
      return { phase: 'cost-cap', active: false, note: 'Stopped before the next step because it could have gone over the cost cap.' };
    default:
      return {
        phase: 'failed',
        active: false,
        note: notes[outcome] ?? (failureCategory ? `The answer failed: ${failureCategory.replace(/_/g, ' ')}.` : 'The answer failed.'),
      };
  }
}

const plural = (count: number, one: string, many: string) => `${count} ${count === 1 ? one : many}`;
const times = (count: number) => (count === 1 ? '' : ` ${count}×`);
/** The words for calls of one tool in a turn, while one of them runs and once all have ended. */
const toolKinds: Record<CoreToolName, [running: (count: number) => string, done: (count: number) => string]> = {
  list_repositories: [(count) => `listing repositories${times(count)}`, (count) => `listed repositories${times(count)}`],
  search_code: [(count) => `searching code${times(count)}`, (count) => `searched code${times(count)}`],
  find_usages: [(count) => `finding usages${times(count)}`, (count) => `found usages${times(count)}`],
  read_file: [(count) => `reading ${plural(count, 'file', 'files')}`, (count) => `read ${plural(count, 'file', 'files')}`],
  list_tree: [
    (count) => (count === 1 ? 'listing a directory' : `listing ${count} directories`),
    (count) => (count === 1 ? 'listed a directory' : `listed ${count} directories`),
  ],
  list_dependencies: [(count) => `listing dependencies${times(count)}`, (count) => `listed dependencies${times(count)}`],
  find_package: [
    (count) => (count === 1 ? 'finding a package' : `finding ${count} packages`),
    (count) => (count === 1 ? 'found a package' : `found ${count} packages`),
  ],
  list_security_findings: [(count) => `listing findings${times(count)}`, (count) => `listed findings${times(count)}`],
  get_security_finding: [
    (count) => `reading ${plural(count, 'finding', 'findings')}`,
    (count) => `read ${plural(count, 'finding', 'findings')}`,
  ],
  list_advisories: [(count) => `listing advisories${times(count)}`, (count) => `listed advisories${times(count)}`],
  get_advisory: [
    (count) => `reading ${plural(count, 'advisory', 'advisories')}`,
    (count) => `read ${plural(count, 'advisory', 'advisories')}`,
  ],
  run_script: [
    (count) => (count === 1 ? 'running a script' : `running ${count} scripts`),
    (count) => (count === 1 ? 'ran a script' : `ran ${count} scripts`),
  ],
  files_list: [(count) => `listing files${times(count)}`, (count) => `listed files${times(count)}`],
  files_read: [(count) => `opening ${plural(count, 'file', 'files')}`, (count) => `opened ${plural(count, 'file', 'files')}`],
  files_write: [(count) => `writing ${plural(count, 'file', 'files')}`, (count) => `wrote ${plural(count, 'file', 'files')}`],
  files_edit: [(count) => `editing ${plural(count, 'file', 'files')}`, (count) => `edited ${plural(count, 'file', 'files')}`],
  return_artifact: [
    (count) => `returning ${plural(count, 'artifact', 'artifacts')}`,
    (count) => `returned ${plural(count, 'artifact', 'artifacts')}`,
  ],
  delegate: [
    (count) => (count === 1 ? 'working on a delegated task' : `working on ${count} delegated tasks`),
    (count) => `delegated ${plural(count, 'task', 'tasks')}`,
  ],
};

type TimelineTool = Pick<BrowserRunTool, 'toolInvocationId' | 'name' | 'state' | 'errorCode' | 'arguments' | 'subagent' | 'stepNumber'>;

/** One turn of the agent: the text a root step wrote, then the calls it made and its subagents' calls in start order. */
export type Turn = { stepNumber: number; text?: string; calls: TimelineTool[] };

/** The run's turns in step order; a step without text or calls has none. */
export function turns(steps: Pick<BrowserRunStepText, 'stepNumber' | 'text'>[], tools: TimelineTool[]): Turn[] {
  const byStep = new Map<number, Turn>();
  const turn = (stepNumber: number) => byStep.get(stepNumber) ?? byStep.set(stepNumber, { stepNumber, calls: [] }).get(stepNumber)!;
  for (const step of steps) if (step.text.trim().length > 0) turn(Number(step.stepNumber)).text = step.text;
  for (const tool of tools) turn(Number(tool.stepNumber)).calls.push(tool);
  return [...byStep.values()].sort((a, b) => a.stepNumber - b.stepNumber);
}

/**
 * The calls of one turn as one line: a single call as its own line ("Read Program.cs in corfedo-platform"), several by kind in first-use
 * order ("Read 3 files, listed a directory"), each kind in the present tense while one of its calls runs.
 */
export function callsLine(calls: Pick<BrowserRunTool, 'name' | 'state' | 'arguments'>[]): ToolLine {
  if (calls.length === 1) return toolLine(calls[0]);
  const kinds = new Map<string, { count: number; running: boolean }>();
  for (const call of calls) {
    const kind = kinds.get(call.name) ?? { count: 0, running: false };
    kinds.set(call.name, { count: kind.count + 1, running: kind.running || call.state === 'started' });
  }
  const text = [...kinds]
    .map(([name, kind]) => {
      const [running, done] = isCoreTool(name)
        ? toolKinds[name]
        : [(count: number) => `using ${name}${times(count)}`, (count: number) => `used ${name}${times(count)}`];
      return (kind.running ? running : done)(kind.count);
    })
    .join(', ');
  return { text: text.charAt(0).toUpperCase() + text.slice(1) };
}

/** A run's length for the activity row: seconds under a minute, then minutes and seconds. */
export function duration(milliseconds: number) {
  const seconds = Math.max(1, Math.round(milliseconds / 1000));
  return seconds < 60 ? `${seconds}s` : `${Math.floor(seconds / 60)}m ${seconds % 60}s`;
}

/**
 * The activity row's label: while the run works, its state when it waits, retries or stops, otherwise the latest turn's calls or
 * "Thinking…" before any; once it ended, how long it took.
 */
export function activityLabel(presented: RunPresentation, runTurns: Turn[], took?: number): ToolLine & { working: boolean } {
  if (!presented.active) return { text: took === undefined ? 'Finished' : `Thought for ${duration(took)}`, working: false };
  if (presented.phase === 'waiting' && presented.note) return { text: presented.note, working: true };
  if (presented.phase === 'retrying') return { text: 'Retrying after an interruption', working: true };
  if (presented.phase === 'stopping') return { text: 'Stopping…', working: true };
  const last = runTurns.findLast((turn) => turn.calls.length > 0);
  return { ...(last ? callsLine(last.calls) : { text: 'Thinking…' }), working: true };
}

/** A timeline line; a code search's query follows the text as written, in the code search syntax, to be shown as code. */
export type ToolLine = { text: string; query?: string };

/**
 * A tool call as one timeline line, such as "Searched corfedo-platform for" with the query `token refresh`, in the present tense while it
 * runs.
 */
export function toolLine(tool: Pick<BrowserRunTool, 'name' | 'state' | 'arguments'>): ToolLine {
  const args = parseArguments(tool.arguments);
  const text = (name: string) => (typeof args[name] === 'string' && (args[name] as string).length > 0 ? (args[name] as string) : undefined);
  const repositories = Array.isArray(args.repositories)
    ? args.repositories.filter((x): x is string => typeof x === 'string').map(shortName)
    : [];
  const where = repositories.length > 0 ? repositories.join(', ') : 'code';
  const verb = (running: string, done: string) => (tool.state === 'started' ? running : done);
  const repository = text('repository') && shortName(text('repository')!);
  switch (tool.name) {
    case 'search_code': {
      const searched = `${verb('Searching', 'Searched')} ${where}`;
      return text('query') ? { text: `${searched} for`, query: text('query') } : { text: searched };
    }
    case 'find_usages': {
      const found = `${verb('Finding', 'Found')} uses in ${where}`;
      return text('name') ? { text: `${found} of`, query: text('name') } : { text: found };
    }
    case 'read_file': {
      const file = text('path')?.split('/').at(-1);
      return { text: `${verb('Reading', 'Read')} ${file ?? 'a file'}${repository ? ` in ${repository}` : ''}` };
    }
    case 'list_tree':
      return {
        text: `${verb('Listing', 'Listed')} ${text('directory') ? `${text('directory')}${repository ? ` in ${repository}` : ''}` : (repository ?? 'a directory')}`,
      };
    case 'list_repositories':
      return { text: `${verb('Listing', 'Listed')} repositories${text('query') ? ` matching ${quoted(text('query')!)}` : ''}` };
    case 'list_dependencies':
      return { text: `${verb('Listing', 'Listed')} dependencies${repository ? ` of ${repository}` : ''}` };
    case 'find_package':
      return { text: `${verb('Finding', 'Found')} ${text('package') ?? 'a package'}` };
    case 'list_security_findings':
      return { text: `${verb('Listing', 'Listed')} findings${repository ? ` in ${repository}` : ''}` };
    case 'get_security_finding':
      return { text: `${verb('Reading', 'Read')} a finding${repository ? ` in ${repository}` : ''}` };
    case 'list_advisories':
      return { text: `${verb('Listing', 'Listed')} advisories${text('query') ? ` matching ${quoted(text('query')!)}` : ''}` };
    case 'get_advisory':
      return { text: `${verb('Reading', 'Read')} ${text('advisory') ?? 'an advisory'}` };
    case 'run_script':
      return { text: verb('Running a script', 'Ran a script') };
    case 'files_list':
      return { text: verb('Listing files', 'Listed files') };
    case 'files_read':
      return { text: `${verb('Opening', 'Opened')} ${text('path') ?? 'a file'}` };
    case 'files_write':
      return { text: `${verb('Writing', 'Wrote')} ${text('path') ?? 'a file'}` };
    case 'files_edit':
      return { text: `${verb('Editing', 'Edited')} ${text('path') ?? 'a file'}` };
    case 'return_artifact':
      return { text: `${verb('Returning', 'Returned')} ${text('name') ?? text('path') ?? 'an artifact'}` };
    case 'delegate':
      return { text: verb('Working on a delegated task', 'Delegated a task') };
    default:
      return { text: `${verb('Using', 'Used')} ${tool.name}` };
  }
}

/** A message's latest run, which the transcript shows, and its earlier attempts, which stay collapsed under "Previous attempt". */
export function attempts(message: Pick<BrowserConversationMessage, 'runs'>): {
  latest?: BrowserConversationRun;
  earlier: BrowserConversationRun[];
} {
  const runs = [...message.runs].sort((a, b) => a.createdAt.localeCompare(b.createdAt));
  return { latest: runs.at(-1), earlier: runs.slice(0, -1) };
}

/**
 * The preview an evidence entry opens, with the lines to highlight in a file: the file, or the listing of a directory (`.` and the
 * empty path are the repository root), at the revision the run read; a whole repository, a finding and an advisory have none.
 */
export function evidenceTarget(
  evidence: Pick<BrowserConversationEvidence, 'kind' | 'repositoryId' | 'revision' | 'path'>,
  lines?: [number, number],
): Exclude<PreviewTarget, { kind: 'repository' }> | undefined {
  if (evidence.path == null || !evidence.repositoryId) return undefined;
  const commit = evidence.revision ?? undefined;
  if (evidence.kind === 'directory')
    return {
      kind: 'directory',
      repositoryId: evidence.repositoryId,
      path: evidence.path === '.' ? '' : evidence.path.replace(/\/+$/, ''),
      commit,
    };
  if (!evidence.path) return undefined;
  return { kind: 'source', repositoryId: evidence.repositoryId, path: evidence.path, lines, commit };
}

/** The first lines of a list of ranges, as a preview highlights them. */
export const firstLines = (ranges: { start: number | string; end: number | string }[]): [number, number] | undefined =>
  ranges.length > 0 ? [Number(ranges[0].start), Number(ranges[0].end)] : undefined;

/**
 * A `cite:` link target: the citation key and the optional lines it points to, `cite:c12`, `cite:c12:40-58` or, for one line,
 * `cite:c12:40`.
 */
export function parseCitation(href: string): { key: string; lines?: [number, number] } | undefined {
  const match = /^cite:(c[1-9][0-9]{0,8})(?::([1-9][0-9]{0,8})(?:-([1-9][0-9]{0,8}))?)?$/.exec(href);
  if (!match) return undefined;
  if (!match[2]) return { key: match[1] };
  const [start, end] = [Number(match[2]), Number(match[3] ?? match[2])];
  return end >= start ? { key: match[1], lines: [start, end] } : undefined;
}

/** An evidence item as a citation needs it, from a run's stored evidence or from a tool call streamed while the run is live. */
export type CitedEvidence = Pick<
  BrowserConversationEvidence,
  'key' | 'kind' | 'repositoryId' | 'repositoryName' | 'revision' | 'path' | 'advisoryId' | 'findingId'
>;
/** Evidence by citation key. */
export type EvidenceLookup = Pick<ReadonlyMap<string, CitedEvidence>, 'get'>;

/**
 * The sources of a completed answer: the files it cites in order of first citation, with the lines of that citation, then the other
 * files and directories its tool calls returned, by repository.
 */
export function answerSources(run: Pick<BrowserConversationRun, 'answer' | 'evidence'>, conversationEvidence: EvidenceLookup) {
  const first = new Map<string, [number, number] | undefined>();
  for (const match of (run.answer ?? '').matchAll(/\]\(\s*(cite:[^\s)]*)\s*\)/g)) {
    const citation = parseCitation(match[1]);
    if (citation && !first.has(citation.key)) first.set(citation.key, citation.lines);
  }
  const entry = (evidence: CitedEvidence, lines?: [number, number]) => {
    const target = evidenceTarget(evidence, lines);
    return target && { token: previewToken(target), evidence, target };
  };
  const cited = [...first].flatMap(([key, lines]) => {
    const item = conversationEvidence.get(key);
    const found = item && entry(item, lines);
    return found ? [found] : [];
  });
  const consulted = run.evidence
    .filter((item) => !first.has(item.key))
    .flatMap((item) => {
      const found = entry(item);
      return found ? [found] : [];
    });
  const repositories = [...new Set(consulted.map((item) => item.evidence.repositoryName ?? 'Repository without access'))].map(
    (repository) => ({
      repository,
      entries: consulted.filter((item) => (item.evidence.repositoryName ?? 'Repository without access') === repository),
    }),
  );
  return { cited, repositories, count: cited.length + consulted.length };
}

/** A row of the Sources menu's Only selected list: a saved context with its owner, or a repository. A missing name has no access now. */
export type SourceRow = { kind: 'context' | 'repository'; id: string; name?: string; owner?: BrowserContextOwner };

/**
 * The rows of the Sources menu: saved contexts (the caller's, then the workspace's) whose name contains the filter, then the repositories
 * found. Selected sources outside those lists come first in their part, so a selection never disappears from the menu.
 */
export function sourceRows(
  selection: { repositories: { repositoryId: string; name?: string | null }[]; contexts: { contextId: string; name?: string | null }[] },
  contexts: readonly BrowserContextSummary[],
  repositories: readonly { repositoryId: string; name: string }[],
  filter: string,
): SourceRow[] {
  const words = filter.trim().toLocaleLowerCase();
  const shown = contexts.filter((context) => context.name.toLocaleLowerCase().includes(words));
  return [
    ...selection.contexts
      .filter((item) => !shown.some((context) => context.contextId === item.contextId))
      .map((item) => ({
        kind: 'context' as const,
        id: item.contextId,
        name: item.name ?? undefined,
        owner: contexts.find((context) => context.contextId === item.contextId)?.owner,
      })),
    ...shown.map((context) => ({ kind: 'context' as const, id: context.contextId, name: context.name, owner: context.owner })),
    ...selection.repositories
      .filter((item) => !repositories.some((result) => result.repositoryId === item.repositoryId))
      .map((item) => ({ kind: 'repository' as const, id: item.repositoryId, name: item.name ?? undefined })),
    ...repositories.map((item) => ({ kind: 'repository' as const, id: item.repositoryId, name: item.name })),
  ];
}

/** Why Send is unavailable, if it is: no usable profile, Only selected without sources, a source without access, an oversized prompt. */
export function sendBlock({
  text,
  sources,
  profile,
}: {
  text: string;
  sources: { mode: 'all' | 'only'; repositories: { name?: string | null }[]; contexts: { name?: string | null }[] };
  profile: { chosen?: string; available: boolean; usable?: boolean };
}): string | undefined {
  if (!profile.chosen) return 'Choose a profile to send.';
  if (!profile.available) return profileUnavailable('send');
  if (profile.usable === false) return 'This profile is not available right now. Choose another profile to send.';
  if (sources.mode === 'only' && sources.repositories.length + sources.contexts.length === 0)
    return 'Select at least one source, or choose All my sources.';
  if ([...sources.repositories, ...sources.contexts].some((source) => !source.name))
    return 'Remove the sources you no longer have access to.';
  if (text.length > maximumMessageLength) return `The message is longer than ${maximumMessageLength.toLocaleString('en-US')} characters.`;
  return undefined;
}
