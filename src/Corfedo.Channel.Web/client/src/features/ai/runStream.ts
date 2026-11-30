import type {
  BrowserAgentRunFrame,
  BrowserAgentRunOpenWait,
  BrowserAgentRunOutcome,
  BrowserAgentRunSnapshot,
  BrowserAgentRunStatus,
  BrowserRunTool,
} from '../../api/generated';
import { BrowserError, correlationOf } from '../../api/http';
import type { SecurityScope } from '../../app/security';

/** An evidence item a completed tool call returned, as `tool_completed` carries it: enough to resolve its citation key and open it. */
export interface StreamedEvidence {
  key: string;
  kind: 'repository' | 'source' | 'directory' | 'finding' | 'advisory';
  /** Absent for an advisory. */
  repositoryId?: string | null;
  repositoryName?: string | null;
  revision?: string | null;
  path?: string | null;
  advisoryId?: string | null;
  findingId?: string | null;
  lines: { start: number; end: number }[];
}

/** A tool call as the timeline shows it; `stepNumber` is the root agent's step that made it, or that started the subagent which made it. */
export type RunToolCall = Pick<
  BrowserRunTool,
  'toolInvocationId' | 'name' | 'state' | 'errorCode' | 'resultCount' | 'arguments' | 'subagent' | 'stepNumber'
>;

// A run as its watch reconstructs it: the root agent's text per step, its status, its tool calls in start order and open waits, the evidence
// its tools returned by citation key, and the journal cursor.
// Text of a step the root has not completed moves to `interrupted` when the root starts a new attempt, as the journal supersedes it;
// `retrying` holds until the new attempt writes.
export interface RunView {
  cursor: number | null;
  status: BrowserAgentRunStatus;
  outcome?: BrowserAgentRunOutcome;
  failureCategory?: string | null;
  rootAgentInstanceId?: string;
  steps: Record<number, string>;
  completedStep: number;
  tools: RunToolCall[];
  openWaits: BrowserAgentRunOpenWait[];
  evidence: Record<string, StreamedEvidence>;
  ended: boolean;
  retrying?: boolean;
  interrupted?: string;
  // The next connection starts without a cursor: the journal after the cursor was not contiguous.
  resync: boolean;
  // A snapshot being received; it replaces the view at its end frame.
  pending?: RunView;
}

export const emptyRun: RunView = {
  cursor: null,
  status: 'queued',
  steps: {},
  completedStep: 0,
  tools: [],
  openWaits: [],
  evidence: {},
  ended: false,
  resync: false,
};

/**
 * The step whose text is the answer so far: the root's last step that wrote any, unless a later step called tools. The text of a step
 * streams as the answer until the step calls tools.
 */
export function answerStep(view: Pick<RunView, 'steps' | 'tools'>): number | undefined {
  const last = Math.max(
    0,
    ...Object.keys(view.steps)
      .map(Number)
      .filter((step) => view.steps[step].length > 0),
  );
  return last > 0 && view.tools.every((tool) => Number(tool.stepNumber) < last) ? last : undefined;
}

/** The answer so far, as `answerStep` chooses it. */
export function answer(view: RunView): string {
  const step = answerStep(view);
  return step === undefined ? '' : view.steps[step];
}

function fromSnapshot(snapshot: BrowserAgentRunSnapshot): RunView {
  return {
    cursor: Number(snapshot.throughSequence),
    status: snapshot.status,
    outcome: snapshot.outcome ?? undefined,
    failureCategory: snapshot.failureCategory,
    rootAgentInstanceId: snapshot.rootAgentInstanceId,
    steps: {},
    completedStep: Number(snapshot.completedStepNumber),
    tools: snapshot.tools,
    openWaits: snapshot.openWaits,
    evidence: {},
    ended: snapshot.status === 'terminal',
    resync: false,
  };
}

type Payload = { kind: string } & Record<string, unknown>;

function apply(view: RunView, payload: Payload): RunView {
  const root = (id: unknown) => id === view.rootAgentInstanceId;
  switch (payload.kind) {
    case 'state_changed':
      return { ...view, status: payload.status as BrowserAgentRunStatus };
    case 'text_delta': {
      const step = payload.stepNumber as number;
      return { ...view, retrying: false, steps: { ...view.steps, [step]: (view.steps[step] ?? '') + (payload.text as string) } };
    }
    case 'step_completed':
      return root(payload.agentInstanceId)
        ? { ...view, retrying: false, completedStep: Math.max(view.completedStep, payload.stepNumber as number) }
        : view;
    case 'attempt_started': {
      if (!root(payload.agentInstanceId)) return view;
      const uncommitted = Object.entries(view.steps)
        .filter(([step]) => Number(step) > view.completedStep)
        .map(([, text]) => text)
        .join('');
      return {
        ...view,
        steps: Object.fromEntries(Object.entries(view.steps).filter(([step]) => Number(step) <= view.completedStep)),
        retrying: (payload.attemptNumber as number) > 1,
        interrupted: uncommitted || view.interrupted,
      };
    }
    // A call starts in the transaction that completes its step, so the root's last completed step made it or started its subagent.
    case 'tool_started':
      return {
        ...view,
        tools: [
          ...view.tools,
          {
            toolInvocationId: payload.toolInvocationId as string,
            name: payload.name as string,
            arguments: (payload.arguments as string | undefined) ?? null,
            state: 'started',
            subagent: !root(payload.agentInstanceId),
            stepNumber: view.completedStep,
          },
        ],
      };
    case 'tool_completed':
      return {
        ...view,
        tools: view.tools.map((x) =>
          x.toolInvocationId !== payload.toolInvocationId
            ? x
            : {
                ...x,
                state: payload.errorCode ? 'failed' : 'completed',
                errorCode: (payload.errorCode as string | undefined) ?? null,
                resultCount: (payload.resultCount as number | undefined) ?? null,
              },
        ),
        openWaits: view.openWaits.filter((x) => x.toolInvocationId !== payload.toolInvocationId),
        evidence: {
          ...view.evidence,
          ...Object.fromEntries(((payload.evidence as StreamedEvidence[] | undefined) ?? []).map((item) => [item.key, item])),
        },
      };
    case 'wait_started':
      return {
        ...view,
        openWaits: [
          ...view.openWaits,
          {
            toolInvocationId: payload.toolInvocationId as string,
            agentInstanceId: payload.agentInstanceId as string,
            kind: payload.waitKind as BrowserAgentRunOpenWait['kind'],
            deadline: payload.deadline as string,
            childInstanceId: (payload.childInstanceId as string | undefined) ?? null,
            name: (payload.name as string | undefined) ?? null,
            arguments: (payload.arguments as string | undefined) ?? null,
          },
        ],
      };
    case 'run_completed':
      return {
        ...view,
        status: 'terminal',
        outcome: payload.outcome as BrowserAgentRunOutcome,
        failureCategory: (payload.failureCategory as string | undefined) ?? null,
        openWaits: [],
        ended: true,
      };
    default:
      return view;
  }
}

/** Applies one frame. Events at or before the cursor are duplicates; an event after a gap marks the view for resynchronization. */
export function reduce(view: RunView, frame: BrowserAgentRunFrame): RunView {
  switch (frame.kind) {
    case 'reset':
      return { ...view, pending: undefined };
    case 'snapshot':
      return frame.snapshot ? { ...view, pending: fromSnapshot(frame.snapshot) } : view;
    case 'snapshot_text': {
      if (!view.pending || !frame.text) return view;
      const step = Number(frame.text.stepNumber);
      return {
        ...view,
        pending: { ...view.pending, steps: { ...view.pending.steps, [step]: (view.pending.steps[step] ?? '') + frame.text.text } },
      };
    }
    case 'snapshot_end': {
      if (!view.pending || view.pending.cursor !== Number(frame.throughSequence)) return view;
      // A key names the same thing for the whole conversation, so evidence streamed before the snapshot stays valid.
      return { ...view.pending, evidence: view.evidence };
    }
    case 'event': {
      const event = frame.event;
      if (!event || view.cursor === null || view.pending) return view;
      const sequence = Number(event.sequence);
      if (sequence <= view.cursor) return view;
      if (sequence !== view.cursor + 1) return { ...view, resync: true };
      return { ...apply(view, event.payload as Payload), cursor: sequence };
    }
    default:
      return view;
  }
}

export interface SseMessage {
  event: string;
  id?: string;
  data: string;
}

/** Splits a server-sent event stream into messages; <c>push</c> takes decoded text in any chunking. */
export class SseParser {
  private buffer = '';
  private event = 'message';
  private id?: string;
  private data: string[] = [];

  push(text: string): SseMessage[] {
    this.buffer += text;
    const messages: SseMessage[] = [];
    let newline: number;
    while ((newline = this.buffer.search(/\r\n|\r|\n/)) >= 0) {
      // A carriage return at the end of the text may be the first half of a CRLF split across chunks.
      if (newline === this.buffer.length - 1 && this.buffer.endsWith('\r')) break;
      const line = this.buffer.slice(0, newline);
      this.buffer = this.buffer.slice(newline + (this.buffer.startsWith('\r\n', newline) ? 2 : 1));
      if (line === '') {
        if (this.data.length > 0) messages.push({ event: this.event, id: this.id, data: this.data.join('\n') });
        this.event = 'message';
        this.id = undefined;
        this.data = [];
        continue;
      }
      if (line.startsWith(':')) continue;
      const colon = line.indexOf(':');
      const field = colon < 0 ? line : line.slice(0, colon);
      const value = colon < 0 ? '' : line.slice(colon + 1).replace(/^ /, '');
      if (field === 'event') this.event = value;
      else if (field === 'data') this.data.push(value);
      else if (field === 'id') this.id = value;
    }
    return messages;
  }
}

/** `open` while frames arrive; `reconnecting` from a dropped or stalled connection until the next one delivers a frame. */
export type WatchConnection = 'connecting' | 'open' | 'reconnecting';

export interface WatchOptions {
  fetch?: typeof fetch;
  delay?: (milliseconds: number, signal: AbortSignal) => Promise<void>;
  // Reconnection backoff bounds; a connection that delivered frames starts again from the minimum. Each wait is jittered to between
  // half and all of the current backoff.
  minimumDelay?: number;
  maximumDelay?: number;
  random?: () => number;
  onConnection?: (state: WatchConnection) => void;
}

function wait(milliseconds: number, signal: AbortSignal) {
  return new Promise<void>((resolve, reject) => {
    if (signal.aborted) {
      reject(signal.reason);
      return;
    }
    const abort = () => {
      clearTimeout(timer);
      reject(signal.reason);
    };
    const timer = setTimeout(() => {
      signal.removeEventListener('abort', abort);
      resolve();
    }, milliseconds);
    signal.addEventListener('abort', abort, { once: true });
  });
}

/**
 * Follows a run until its terminal event, reconnecting from its cursor after a dropped connection, a server error or a heartbeat that
 * reports events committed after the cursor, and from a snapshot after a gap. A refused watch (401, 403, 404) ends with its error; 401
 * also ends the security scope's session. Aborting the signal or the scope closes this subscription only; cancelling the run is a
 * separate request.
 */
export async function watchRun(
  scope: Pick<SecurityScope, 'run' | 'signal'>,
  runId: string,
  onView: (view: RunView) => void,
  caller: AbortSignal,
  options: WatchOptions = {},
): Promise<RunView> {
  const signal = AbortSignal.any([scope.signal, caller]);
  const request = options.fetch ?? fetch;
  const delay = options.delay ?? wait;
  const minimum = options.minimumDelay ?? 500;
  const maximum = options.maximumDelay ?? 15_000;
  const random = options.random ?? Math.random;
  const connection = (state: WatchConnection) => {
    if (state !== reported) {
      reported = state;
      options.onConnection?.(state);
    }
  };
  let reported: WatchConnection | undefined;
  let view = emptyRun;
  let backoff = minimum;
  connection('connecting');
  while (!view.ended) {
    let progressed = false;
    try {
      await scope.run(async (combined) => {
        const after = view.resync || view.cursor === null ? '' : `?after=${view.cursor}`;
        if (view.resync) view = emptyRun;
        // A snapshot cut off by a dropped connection is not resumed; the next one replaces it.
        view = { ...view, pending: undefined };
        const response = await request(`/web-api/ai/runs/${encodeURIComponent(runId)}/events${after}`, {
          headers: { Accept: 'text/event-stream' },
          credentials: 'same-origin',
          cache: 'no-store',
          signal: combined,
        });
        if (!response.ok) {
          const failure = (await response.json().catch(() => undefined)) as { error?: string; message?: string } | undefined;
          throw new BrowserError(
            response.status,
            failure?.error ?? 'request_failed',
            failure?.message ?? 'The run cannot be followed.',
            correlationOf(response),
          );
        }
        if (!response.body) return;
        const reader = response.body.pipeThrough(new TextDecoderStream()).getReader();
        combined.addEventListener(
          'abort',
          () => {
            void reader.cancel();
          },
          { once: true },
        );
        const parser = new SseParser();
        for (;;) {
          const { done, value } = await reader.read();
          if (done) return;
          for (const message of parser.push(value)) {
            let frame: BrowserAgentRunFrame;
            try {
              frame = JSON.parse(message.data) as BrowserAgentRunFrame;
            } catch {
              throw new BrowserError(502, 'invalid_frame', 'The run stream sent an unreadable frame.');
            }
            progressed = true;
            connection('open');
            // The reader stalled: the journal holds events this connection did not deliver.
            if (frame.kind === 'heartbeat' && view.cursor !== null && Number(frame.lastCommittedSequence) > view.cursor) {
              await reader.cancel();
              return;
            }
            view = reduce(view, frame);
            onView(view);
            if (view.ended || view.resync || combined.aborted) {
              await reader.cancel();
              return;
            }
          }
        }
      }, signal);
    } catch (error) {
      if (signal.aborted) throw error;
      if (error instanceof BrowserError && ((error.status < 500 && error.status !== 429) || error.code === 'invalid_frame')) throw error;
    }
    if (view.ended) break;
    signal.throwIfAborted();
    connection('reconnecting');
    if (progressed) backoff = minimum;
    await delay(Math.round(backoff * (0.5 + random() / 2)), signal);
    backoff = Math.min(backoff * 2, maximum);
  }
  return view;
}
