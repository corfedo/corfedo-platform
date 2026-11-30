import { useContext, useEffect, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { ChevronRightIcon, FileCodeIcon, FolderIcon, LinkIcon, ListTreeIcon, RotateCcwIcon } from 'lucide-react';
import type { BrowserAiContextReference, BrowserConversationRun, BrowserMessageSources } from '../../../api/generated';
import { CopyButton } from '../../../components/corfedo/CodeSnippet';
import { diagramNodeReference, type ContextReference } from '../../../components/corfedo/Context';
import { ShortPath } from '../../../components/corfedo/Evidence';
import { Markdown } from '../../../components/corfedo/Markdown';
import { PreviewPanel } from '../../../components/corfedo/PreviewPanel';
import { revealSettleMs, StreamingMarkdown } from '../../../components/corfedo/StreamingMarkdown';
import { useSecurityScope } from '../../../app/context';
import { answer as liveAnswer, answerStep, type RunView } from '../../ai/runStream';
import { parseArguments, readableArguments } from '../../ai/toolArguments';
import { isCoreTool, toolIcon } from '../../ai/tools';
import { runScopes } from '../../runs/model';
import { traceLevelsQuery } from '../../runs/queries';
import {
  activityLabel,
  answerSources,
  callsLine,
  presentRun,
  toolLine,
  turns,
  type RunPresentation,
  type ToolLine,
  type Turn,
} from '../model';
import { Button } from '@/components/ui/button';
import { Collapsible, CollapsibleContent, CollapsibleTrigger } from '@/components/ui/collapsible';
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip';
import { cn } from '@/lib/utils';
import { Artifacts } from './Artifacts';
import { ConversationEvidence, PreviewState, useCitations } from './Citations';

/** Whether `active` is true, or turned false in this component less than `ms` ago. */
function useLingering(active: boolean, ms: number) {
  const [previous, setPrevious] = useState(active);
  const [lingering, setLingering] = useState(false);
  if (previous !== active) {
    setPrevious(active);
    setLingering(!active);
  }
  useEffect(() => {
    if (!lingering) return;
    const timer = window.setTimeout(() => setLingering(false), ms);
    return () => window.clearTimeout(timer);
  }, [lingering, ms]);
  return active || lingering;
}

/**
 * One run of a message: its activity row, the text under it (streamed while live) and its state and message actions. While the run works,
 * the latest text the agent wrote shows under the row, since it may be the answer; newer text replaces it and the replaced text moves into
 * the activity. Once the run ended, the answer shows there, followed by the artifacts it returned.
 */
export function Answer({
  conversationId,
  run,
  live,
  sources,
  references,
  latest,
  limitNote,
  retry,
  onAsk,
}: {
  conversationId: string;
  run: BrowserConversationRun;
  live?: RunView;
  sources: BrowserMessageSources;
  references: BrowserAiContextReference[];
  latest: boolean;
  limitNote?: string;
  retry?: { disabled: boolean; onRetry: () => void };
  onAsk: (reference: ContextReference) => void;
}) {
  const status = live?.status ?? run.status;
  const presented = presentRun(
    { status, outcome: live?.outcome ?? run.outcome, failureCategory: live?.failureCategory ?? run.failureCategory },
    live,
  );
  // The live view shows the run until the thread's read has it ended.
  const current = live && (presented.active || run.status !== 'terminal') ? live : undefined;
  const runTurns = useMemo(
    () =>
      current
        ? turns(
            Object.entries(current.steps).map(([step, value]) => ({ stepNumber: Number(step), text: value })),
            current.tools,
          )
        : turns(run.steps, run.tools),
    [current, run.steps, run.tools],
  );
  const shownStep = presented.active ? runTurns.findLast((turn) => turn.text)?.stepNumber : current ? answerStep(current) : undefined;
  const text =
    (presented.active ? runTurns.find((turn) => turn.stepNumber === shownStep)?.text : current ? liveAnswer(current) : run.answer) ?? '';
  const activity = useMemo(
    () => runTurns.map((turn) => (turn.stepNumber === shownStep ? { ...turn, text: undefined } : turn)),
    [runTurns, shownStep],
  );
  const revealing = useLingering(presented.active, revealSettleMs);
  // An answer seen streaming keeps its renderer and its key once it completes, so it does not render again; the step it streamed in stays
  // its key after the thread's read, which no longer names the step.
  const [streamed, setStreamed] = useState(presented.active);
  if (presented.active && !streamed) setStreamed(true);
  const [streamedStep, setStreamedStep] = useState(shownStep);
  if (shownStep !== undefined && shownStep !== streamedStep) setStreamedStep(shownStep);
  const conversationEvidence = useContext(ConversationEvidence);
  const sourceCount = useMemo(() => answerSources(run, conversationEvidence).count, [run, conversationEvidence]);
  const resolve = useCitations();
  const askNode = useMemo(
    () => (title: string, node: string) => onAsk(diagramNodeReference(title, node, { runId: run.runId })),
    [onAsk, run.runId],
  );
  const scope = useSecurityScope();
  const traces = runScopes(useQuery(traceLevelsQuery(scope)).data?.access);
  const ended = !presented.active;
  // A run seen to end before the thread's read has its end time is timed to when it was seen to end.
  const [endedAt, setEndedAt] = useState<number>();
  if (ended && endedAt === undefined) setEndedAt(Date.now());
  const took = ended ? (run.completedAt ? Date.parse(run.completedAt) : (endedAt ?? Date.now())) - Date.parse(run.createdAt) : undefined;
  return (
    <article className="group/answer grid gap-4 text-base leading-7" aria-busy={presented.active}>
      <Activity
        turns={activity}
        label={activityLabel(presented, runTurns, took)}
        createdAt={run.createdAt}
        working={presented.active}
        profileName={run.profileName}
        sources={sources}
        references={references}
        reference={resolve}
      />
      {live?.interrupted && (
        <details className="text-sm text-muted-foreground">
          <summary className="cursor-pointer">Interrupted output</summary>
          <p className="mt-2 whitespace-pre-wrap">{live.interrupted}</p>
        </details>
      )}
      {/* Text of another step remounts, so it streams in from its start. */}
      {text && (
        <div key={shownStep ?? streamedStep ?? 'answer'} data-context="text" data-run={run.runId}>
          {streamed ? (
            <StreamingMarkdown text={text} streaming={revealing} reference={resolve} onAsk={askNode} />
          ) : (
            <Markdown text={text} reference={resolve} onAsk={askNode} />
          )}
        </div>
      )}
      {ended && <Artifacts conversationId={conversationId} artifacts={run.artifacts} />}
      <RunState presented={presented} limitNote={limitNote} />
      {ended && presented.phase === 'completed' && sourceCount === 0 && <p className="text-sm text-muted-foreground">No sources used</p>}
      {/* Message actions show on hover and keyboard focus, and always on touch screens and under a latest answer that did not complete. */}
      {ended && (
        <div
          className={cn(
            '-mt-2 -ml-2 flex items-center gap-0.5',
            !(latest && presented.phase !== 'completed') &&
              `opacity-0 transition-opacity duration-150
      group-hover/answer:opacity-100 focus-within:opacity-100 pointer-coarse:opacity-100 motion-reduce:transition-none`,
          )}
        >
          {text && (
            <Tooltip>
              <TooltipTrigger asChild>
                <CopyButton iconOnly label="Copy answer" text={text} />
              </TooltipTrigger>
              <TooltipContent>Copy</TooltipContent>
            </Tooltip>
          )}
          {sourceCount > 0 && <SourcesButton run={run} count={sourceCount} />}
          <Tooltip>
            <TooltipTrigger asChild>
              <CopyButton
                iconOnly
                label="Copy link to message"
                icon={<LinkIcon aria-hidden="true" />}
                text={() => `${window.location.origin}${window.location.pathname}#run-${run.runId}`}
              />
            </TooltipTrigger>
            <TooltipContent>Copy link</TooltipContent>
          </Tooltip>
          {latest && retry && (
            <Tooltip>
              <TooltipTrigger asChild>
                <Button
                  variant="ghost"
                  size="icon-sm"
                  aria-label="Retry"
                  disabled={retry.disabled}
                  onClick={retry.onRetry}
                  className="text-muted-foreground"
                >
                  <RotateCcwIcon />
                </Button>
              </TooltipTrigger>
              <TooltipContent>Retry</TooltipContent>
            </Tooltip>
          )}
          {/* The thread is the owner's, so its runs are visible when own runs or every run have Structure. */}
          {(traces.mine || traces.all) && (
            <Tooltip>
              <TooltipTrigger asChild>
                <Button asChild variant="ghost" size="icon-sm" className="text-muted-foreground">
                  <Link to="/traces/$runId" params={{ runId: run.runId }} search={{}} aria-label="View trace">
                    <ListTreeIcon />
                  </Link>
                </Button>
              </TooltipTrigger>
              <TooltipContent>View trace</TooltipContent>
            </Tooltip>
          )}
        </div>
      )}
    </article>
  );
}

/** The notes of a run that ended; the activity row shows the state of a run that works. */
function RunState({ presented, limitNote }: { presented: RunPresentation; limitNote?: string }) {
  const line = (children: ReactNode, tone?: 'warning') => (
    <p role="status" className={cn('text-sm', tone ? 'text-destructive' : 'text-muted-foreground')}>
      {children}
    </p>
  );
  switch (presented.phase) {
    case 'starting':
    case 'running':
    case 'waiting':
    case 'retrying':
    case 'stopping':
      return null;
    case 'stopped':
      return line('Stopped');
    case 'limit':
      return line(limitNote ?? 'A monthly AI limit was reached.', 'warning');
    case 'completed':
      return presented.note ? line(presented.note) : null;
    default:
      return line(presented.note, 'warning');
  }
}

// Expanding and collapsing slide the content open and shut; the global reduced-motion rule stops the animation.
const collapsible = 'overflow-hidden data-[state=closed]:animate-collapsible-up data-[state=open]:animate-collapsible-down';
const chevron = 'shrink-0 transition-transform duration-200 group-data-[state=open]:rotate-90 motion-reduce:transition-none';

/**
 * The run's activity row: one line that shimmers while the run works, naming the latest calls
 * or "Thinking…" with the seconds since the run started, and once the run ended how long it took. It starts closed and changes only when
 * the reader opens or closes it. Open, it shows the text the agent wrote between calls and each turn's calls, then the sources, context and
 * profile. A turn's calls are one line that expands to each call; a turn with one call shows that call.
 */
function Activity({
  turns: activity,
  label,
  createdAt,
  working,
  profileName,
  sources,
  references,
  reference,
}: {
  turns: Turn[];
  label: ToolLine & { working: boolean };
  createdAt: string;
  working: boolean;
  profileName?: string | null;
  sources: BrowserMessageSources;
  references: BrowserAiContextReference[];
  reference: (href: string, also: string[]) => ReactNode | undefined;
}) {
  const [open, setOpen] = useState(false);
  // A row that appears while the run works enters with its first label.
  const [appear] = useState(working);
  return (
    <Collapsible open={open} onOpenChange={setOpen} className="min-w-0 text-sm text-muted-foreground">
      <CollapsibleTrigger className="group flex w-fit max-w-full items-center gap-1.5 rounded-sm text-left hover:text-foreground">
        <RowLabel line={label} shimmer={label.working} appear={appear} since={createdAt} />
        <ChevronRightIcon className={cn('size-3.5', chevron, appear && 'animate-row-label-in')} aria-hidden="true" />
      </CollapsibleTrigger>
      <CollapsibleContent className={collapsible}>
        <div className="mt-2.5 ml-0.5 grid gap-2.5 border-l pl-3.5">
          {activity.length > 0 && (
            <ol aria-label="Activity" className="grid gap-2.5">
              {activity.flatMap((turn) =>
                [
                  turn.text && (
                    <li key={`text-${turn.stepNumber}`}>
                      <Markdown text={turn.text} size="sm" reference={reference} className="text-muted-foreground" />
                    </li>
                  ),
                  turn.calls.length > 0 && (
                    <li key={`calls-${turn.stepNumber}`}>
                      <Calls calls={turn.calls} working={working} />
                    </li>
                  ),
                ].filter(Boolean),
              )}
            </ol>
          )}
          <p>
            {sources.mode === 'all'
              ? 'Sources: all my sources.'
              : `Sources: only ${[
                  ...sources.repositories.map((item) => item.name ?? 'a repository without access'),
                  ...sources.savedContexts.map((item) => item.name ?? 'a saved context without access'),
                ].join(', ')}.`}
          </p>
          {references.length > 0 && <p>Context: {references.map((item) => item.label).join(', ')}</p>}
          <p>Profile: {profileName ?? 'unavailable'}</p>
        </div>
      </CollapsibleContent>
    </Collapsible>
  );
}

/**
 * The row's label, with the seconds since `since` while it shimmers. A changed label cross-fades with the one before it while the row's
 * width moves between theirs; a run that starts working grows its first label in from nothing.
 */
function RowLabel({ line: { text, query }, shimmer, appear, since }: { line: ToolLine; shimmer: boolean; appear: boolean; since: string }) {
  const key = `${shimmer}:${text}:${query ?? ''}`;
  const [shown, setShown] = useState<{ key: string; current: Label; previous?: Label; change: number }>(() => ({
    key,
    current: { line: { text, query }, shimmer },
    previous: appear ? { line: { text: '' }, shimmer: false } : undefined,
    change: 0,
  }));
  if (shown.key !== key) setShown({ key, current: { line: { text, query }, shimmer }, previous: shown.current, change: shown.change + 1 });
  const box = useRef<HTMLSpanElement>(null);
  useLayoutEffect(() => {
    const element = box.current;
    if (!element || !shown.previous || element.children.length < 2) return;
    const [from, to] = [...element.children] as HTMLElement[];
    element.style.width = `${from.offsetWidth}px`;
    void element.offsetWidth;
    element.style.width = `${to.offsetWidth}px`;
    const timer = window.setTimeout(() => {
      element.style.width = '';
      setShown((value) => (value.change === shown.change ? { ...value, previous: undefined } : value));
    }, labelChangeMs);
    return () => window.clearTimeout(timer);
  }, [shown.change, shown.previous]);
  const span = (label: Label, motion?: string) => (
    <span className={cn('col-start-1 row-start-1 flex max-w-full min-w-0 items-center gap-1.5', motion)}>
      <span className={cn('truncate', label.shimmer && 'shimmer')}>
        <LineText line={label.line} />
      </span>
      {label.shimmer && <Elapsed since={since} />}
    </span>
  );
  return (
    <span
      ref={box}
      className="inline-grid min-w-0 grid-cols-[minmax(0,auto)] justify-items-start overflow-hidden transition-[width] duration-[550ms] ease-in-out motion-reduce:transition-none"
    >
      {shown.previous && span(shown.previous, 'animate-row-label-out')}
      {span(shown.current, shown.previous && 'animate-row-label-in')}
    </span>
  );
}
type Label = { line: ToolLine; shimmer: boolean };

/** A timeline line; a code search's query follows as code, as the model wrote it. */
function LineText({ line }: { line: ToolLine }) {
  return (
    <>
      {line.text}
      {line.query && (
        <>
          {' '}
          <code className="font-mono text-code">{line.query}</code>
        </>
      )}
    </>
  );
}
/** How long the row's label takes to change (`--animate-row-label-in` and `-out`). */
const labelChangeMs = 550;

/** The seconds since the run started, counting while it works. */
function Elapsed({ since }: { since: string }) {
  const [now, setNow] = useState(Date.now);
  useEffect(() => {
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, []);
  return <span className="shrink-0 text-xs tabular-nums opacity-70">{Math.max(0, Math.floor((now - Date.parse(since)) / 1000))}s</span>;
}

/** A turn's calls: one call as itself, several as one line by kind that expands to each call. */
function Calls({ calls, working }: { calls: Turn['calls']; working: boolean }) {
  if (calls.length === 1) return <ToolCall tool={calls[0]} working={working} />;
  const running = working && calls.some((call) => call.state === 'started');
  const icons = [...new Set(calls.map((call) => toolIcon(call.name)))].slice(0, 3);
  return (
    <Collapsible className="min-w-0">
      <CollapsibleTrigger className="group flex w-fit max-w-full items-center gap-1.5 rounded-sm text-left hover:text-foreground">
        <span className="flex shrink-0 gap-0.5">
          {icons.map((Icon, index) => (
            <Icon key={index} className="size-3.5" aria-hidden="true" />
          ))}
        </span>
        <span className={cn('truncate', running && 'shimmer')}>
          <LineText line={callsLine(calls)} />
        </span>
        <ChevronRightIcon className={cn('size-3', chevron)} aria-hidden="true" />
      </CollapsibleTrigger>
      <CollapsibleContent className={collapsible}>
        <ol className="grid gap-1.5 pt-1.5 pl-5">
          {calls.map((call) => (
            <li key={call.toolInvocationId}>
              <ToolCall tool={call} working={working} />
            </li>
          ))}
        </ol>
      </CollapsibleContent>
    </Collapsible>
  );
}

/** One tool call; with arguments it expands to show them. */
function ToolCall({ tool, working }: { tool: Turn['calls'][number]; working: boolean }) {
  const Icon = toolIcon(tool.name);
  const line = (
    <>
      <Icon className="size-3.5 shrink-0" aria-hidden="true" />
      <span className={cn('truncate', working && tool.state === 'started' && 'shimmer')}>
        <LineText line={toolLine(tool)} />
      </span>
      {tool.state === 'failed' && (
        <span className="shrink-0 text-destructive">{tool.errorCode === 'cancelled' ? 'Stopped' : 'Failed'}</span>
      )}
    </>
  );
  const indent = tool.subagent && 'pl-5';
  if (!tool.arguments) return <span className={cn('flex min-w-0 items-center gap-1.5', indent)}>{line}</span>;
  return (
    <Collapsible className={cn('min-w-0', indent)}>
      <CollapsibleTrigger className="group flex w-fit max-w-full items-center gap-1.5 rounded-sm text-left hover:text-foreground">
        {line}
        <ChevronRightIcon className={cn('size-3', chevron)} aria-hidden="true" />
      </CollapsibleTrigger>
      <CollapsibleContent className={collapsible}>
        <Arguments name={tool.name} text={tool.arguments} />
      </CollapsibleContent>
    </Collapsible>
  );
}

const argumentNames: Record<string, string> = {
  repository: 'Repository',
  repositories: 'Repositories',
  query: 'Query',
  path: 'Path',
  directory: 'Directory',
  task: 'Task',
  code: 'Script',
  package: 'Package',
  version: 'Version',
  advisory: 'Advisory',
  finding: 'Finding',
  severities: 'Severities',
  states: 'States',
};

/** A call's arguments: the fields of a known tool by name, other tools' arguments as formatted JSON. */
function Arguments({ name, text }: { name: string; text: string }) {
  const fields = Object.entries(parseArguments(text)).filter(
    ([field, value]) => argumentNames[field] && (typeof value === 'string' || typeof value === 'number' || Array.isArray(value)),
  );
  if (!isCoreTool(name) || fields.length === 0)
    return (
      <pre className="mt-1 overflow-x-auto rounded-md bg-muted p-2 font-mono text-xs whitespace-pre-wrap text-foreground">
        {readableArguments(text)}
      </pre>
    );
  return (
    <dl className="mt-1 grid gap-0.5 pl-5">
      {fields.map(([field, value]) => (
        <div key={field}>
          <dt className="text-xs">{argumentNames[field]}</dt>
          <dd className="font-mono text-xs wrap-anywhere whitespace-pre-wrap text-foreground">
            {Array.isArray(value) ? value.join(', ') : String(value)}
          </dd>
        </div>
      ))}
    </dl>
  );
}

function SourcesButton({ run, count }: { run: BrowserConversationRun; count: number }) {
  const { sources, showSources } = useContext(PreviewState);
  return (
    <Button
      variant="ghost"
      size="sm"
      className="text-muted-foreground"
      aria-pressed={sources === run.runId}
      onClick={() => showSources(run.runId)}
    >
      <FileCodeIcon />
      {count} {count === 1 ? 'source' : 'sources'}
    </Button>
  );
}

/** The Sources list of an answer in the preview panel; choosing a source opens it in the panel, with Back returning to the list. */
export function SourcesPanel({
  run,
  onOpen,
  onClose,
}: {
  run: BrowserConversationRun;
  onOpen: (token: string) => void;
  onClose: () => void;
}) {
  const { cited, repositories } = answerSources(run, useContext(ConversationEvidence));
  const row = (item: ReturnType<typeof answerSources>['cited'][number], repository?: string) => (
    <li key={item.token}>
      <button
        type="button"
        onClick={() => onOpen(item.token)}
        className="flex w-full min-w-0 items-start gap-2 rounded-md px-2 py-1.5 text-left hover:bg-accent"
      >
        {item.target.kind === 'source' ? (
          <FileCodeIcon className="mt-0.5 size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
        ) : (
          <FolderIcon className="mt-0.5 size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
        )}
        <span className="grid min-w-0 flex-1">
          <ShortPath path={item.target.path || '.'} lines={item.target.kind === 'source' ? item.target.lines : undefined} />
          {repository && <span className="truncate text-xs text-muted-foreground">{repository}</span>}
        </span>
      </button>
    </li>
  );
  return (
    <PreviewPanel icon={<FileCodeIcon className="text-evidence-foreground" />} title="Sources" onClose={onClose}>
      <div className="grid gap-4 px-2 py-3">
        {cited.length > 0 && (
          <section className="grid gap-1">
            <h3 className="px-2 text-xs font-medium text-muted-foreground">Cited</h3>
            <ul className="grid">{cited.map((item) => row(item, item.evidence.repositoryName ?? 'Repository without access'))}</ul>
          </section>
        )}
        {repositories.length > 0 && (
          <section className="grid gap-1">
            <h3 className="px-2 text-xs font-medium text-muted-foreground">Also consulted</h3>
            {repositories.map((group) => (
              <div key={group.repository} className="grid">
                <h4 className="truncate px-2 py-1 text-xs text-muted-foreground">{group.repository}</h4>
                <ul className="grid">{group.entries.map((item) => row(item))}</ul>
              </div>
            ))}
          </section>
        )}
      </div>
    </PreviewPanel>
  );
}
