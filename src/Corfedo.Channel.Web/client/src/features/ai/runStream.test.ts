import { describe, expect, it } from 'vitest';
import type { BrowserAgentRunFrame, BrowserAgentRunSnapshot } from '../../api/generated';
import { BrowserError } from '../../api/http';
import { answer, answerStep, emptyRun, reduce, SseParser, watchRun, type RunView } from './runStream';

const root = '00000000-0000-0000-0000-000000000001';

function snapshot(through: number, extra: Partial<BrowserAgentRunSnapshot> = {}): BrowserAgentRunFrame {
  return {
    kind: 'snapshot',
    snapshot: {
      throughSequence: through,
      status: 'running',
      rootAgentInstanceId: root,
      tools: [],
      openWaits: [],
      completedStepNumber: 0,
      ...extra,
    },
  };
}
const text = (stepNumber: number, value: string): BrowserAgentRunFrame => ({ kind: 'snapshot_text', text: { stepNumber, text: value } });
const end = (through: number): BrowserAgentRunFrame => ({ kind: 'snapshot_end', throughSequence: through });
const event = (sequence: number, payload: Record<string, unknown>): BrowserAgentRunFrame => ({
  kind: 'event',
  event: { sequence, executionVersion: 1, kind: payload.kind as string, payload },
});
const fold = (frames: BrowserAgentRunFrame[], from: RunView = emptyRun) => frames.reduce(reduce, from);

describe('run view reducer', () => {
  it('keeps the text of an interrupted step apart while the root retries', () => {
    const view = fold([
      snapshot(1),
      end(1),
      event(2, { kind: 'text_delta', agentInstanceId: root, stepNumber: 1, text: 'Done.' }),
      event(3, { kind: 'step_completed', agentInstanceId: root, stepNumber: 1 }),
      event(4, { kind: 'text_delta', agentInstanceId: root, stepNumber: 2, text: 'Half' }),
      event(5, { kind: 'attempt_started', agentInstanceId: root, attemptNumber: 2 }),
    ]);
    expect([answer(view), view.retrying, view.interrupted]).toEqual(['Done.', true, 'Half']);
    const resumed = reduce(view, event(6, { kind: 'text_delta', agentInstanceId: root, stepNumber: 2, text: 'Whole' }));
    expect([answer(resumed), resumed.retrying]).toEqual(['Whole', false]);
  });

  it('applies a snapshot at its end frame and continues contiguously, ignoring duplicates', () => {
    const started = fold([snapshot(3), text(1, 'Hel'), text(1, 'lo')]);
    expect(started.cursor).toBeNull();
    const view = fold(
      [end(3), event(3, { kind: 'text_delta', stepNumber: 1, text: 'x' }), event(4, { kind: 'text_delta', stepNumber: 1, text: ' world' })],
      started,
    );
    expect([view.cursor, answer(view)]).toEqual([4, 'Hello world']);
    expect(reduce(view, event(4, { kind: 'text_delta', stepNumber: 1, text: '!' }))).toBe(view);
  });

  it('marks a gap for resynchronization instead of skipping events', () => {
    const view = fold([snapshot(3), end(3), event(5, { kind: 'state_changed', status: 'cancel_requested' })]);
    expect([view.resync, view.cursor, view.status]).toEqual([true, 3, 'running']);
  });

  it('drops the root step in progress when the root starts a new attempt', () => {
    const view = fold([
      snapshot(4, { completedStepNumber: 1 }),
      text(1, 'Looking.'),
      text(2, 'Partial'),
      end(4),
      event(5, { kind: 'attempt_started', agentInstanceId: root, attemptNumber: 2 }),
      event(6, { kind: 'text_delta', stepNumber: 2, text: 'Final' }),
    ]);
    expect(view.steps).toEqual({ 1: 'Looking.', 2: 'Final' });
  });

  it('tracks waits and tools, and ends at the terminal event', () => {
    const waiting = fold([
      snapshot(1),
      end(1),
      event(2, { kind: 'tool_started', agentInstanceId: root, toolInvocationId: 't', name: 'open_editor' }),
      event(3, {
        kind: 'wait_started',
        agentInstanceId: root,
        toolInvocationId: 't',
        waitKind: 'client_tool',
        deadline: '2026-10-20T00:00:00Z',
        name: 'open_editor',
        arguments: '{}',
      }),
      event(4, { kind: 'state_changed', status: 'waiting_for_client' }),
    ]);
    expect([waiting.status, waiting.openWaits.map((x) => x.name), waiting.tools.map((x) => x.state)]).toEqual([
      'waiting_for_client',
      ['open_editor'],
      ['started'],
    ]);
    const ended = fold(
      [
        event(5, { kind: 'tool_completed', agentInstanceId: root, toolInvocationId: 't', durationMilliseconds: 3, errorCode: 'cancelled' }),
        event(6, { kind: 'run_completed', outcome: 'cancelled' }),
      ],
      waiting,
    );
    expect([ended.openWaits.length, ended.tools.map((x) => [x.state, x.errorCode]), ended.status, ended.outcome, ended.ended]).toEqual([
      0,
      [['failed', 'cancelled']],
      'terminal',
      'cancelled',
      true,
    ]);
  });

  it('keeps each call with its arguments under the root step that made it or delegated to its subagent', () => {
    const view = fold([
      snapshot(1),
      end(1),
      event(2, { kind: 'text_delta', stepNumber: 1, text: 'Looking.' }),
      event(3, { kind: 'step_completed', agentInstanceId: root, stepNumber: 1 }),
      event(4, { kind: 'tool_started', agentInstanceId: root, toolInvocationId: 'd', name: 'delegate', arguments: '{"task":"Find it."}' }),
      event(5, { kind: 'step_completed', agentInstanceId: 'child', stepNumber: 1 }),
      event(6, {
        kind: 'tool_started',
        agentInstanceId: 'child',
        toolInvocationId: 'g',
        name: 'search_code',
        arguments: '{"query":"needle"}',
      }),
      event(7, { kind: 'tool_completed', agentInstanceId: 'child', toolInvocationId: 'g', durationMilliseconds: 3, resultCount: 2 }),
    ]);
    expect(view.tools.map((x) => [x.name, x.stepNumber, x.subagent, x.state, x.arguments])).toEqual([
      ['delegate', 1, false, 'started', '{"task":"Find it."}'],
      ['search_code', 1, true, 'completed', '{"query":"needle"}'],
    ]);
    // Text of a step that called tools is not the answer; the next step's text is.
    expect(answer(view)).toBe('');
    const answering = fold([event(8, { kind: 'text_delta', stepNumber: 2, text: 'Found.' })], view);
    expect([answerStep(answering), answer(answering)]).toEqual([2, 'Found.']);
  });

  it('collects the evidence entries of completed tool calls by key and keeps them across a snapshot', () => {
    const entry = {
      key: 'c3',
      kind: 'source',
      repositoryId: '42',
      repositoryName: 'github.com/corfedo/alpha',
      revision: 'a'.repeat(40),
      path: 'src/a.cs',
      lines: [{ start: 4, end: 9 }],
    };
    const view = fold([
      snapshot(1),
      end(1),
      event(2, { kind: 'tool_started', agentInstanceId: root, toolInvocationId: 't', name: 'read_file' }),
      event(3, { kind: 'tool_completed', agentInstanceId: root, toolInvocationId: 't', durationMilliseconds: 3, evidence: [entry] }),
    ]);
    expect(view.evidence).toEqual({ c3: entry });
    const resumed = fold([snapshot(5), end(5)], view);
    expect(resumed.evidence).toEqual({ c3: entry });
  });

  it('replaces the view after a reset', () => {
    const before = fold([snapshot(2), text(1, 'Old'), end(2)]);
    const after = fold(
      [
        { kind: 'reset', resetReason: 'below_replay_floor', throughSequence: 9 },
        snapshot(9, { status: 'terminal', outcome: 'completed', completedStepNumber: 1 }),
        text(1, 'New'),
        end(9),
      ],
      before,
    );
    expect([after.cursor, answer(after), after.ended]).toEqual([9, 'New', true]);
  });
});

describe('server-sent event parser', () => {
  it('assembles messages across chunks and line endings', () => {
    const parser = new SseParser();
    expect(parser.push('event: snap')).toEqual([]);
    expect(parser.push('shot\r\ndata: {"a":1}\r\n\r\n: comment\nid: 7\nevent: event\ndata: x\ndata: y\n')).toEqual([
      { event: 'snapshot', id: undefined, data: '{"a":1}' },
    ]);
    expect(parser.push('\n')).toEqual([{ event: 'event', id: '7', data: 'x\ny' }]);
  });

  it('keeps a CRLF split across chunks as one line ending', () => {
    const parser = new SseParser();
    expect(parser.push('data: a\r')).toEqual([]);
    expect(parser.push('\ndata: b\r\n\r\n')).toEqual([{ event: 'message', id: undefined, data: 'a\nb' }]);
  });
});

function stream(frames: BrowserAgentRunFrame[], close = true): Response {
  const body = frames.map((frame) => `event: x\ndata: ${JSON.stringify(frame)}\n\n`).join('');
  return new Response(
    new ReadableStream({
      start(controller) {
        controller.enqueue(new TextEncoder().encode(body));
        if (close) controller.close();
      },
    }),
    { headers: { 'content-type': 'text/event-stream' } },
  );
}
function scopeOf(lifetime = new AbortController()) {
  return {
    signal: lifetime.signal,
    run: <T>(operation: (signal: AbortSignal) => Promise<T>, signal?: AbortSignal) => {
      lifetime.signal.throwIfAborted();
      return operation(signal ? AbortSignal.any([lifetime.signal, signal]) : lifetime.signal);
    },
  };
}
const scope = scopeOf();

describe('run watch', () => {
  it('reconnects from its cursor after a dropped connection and after a server error, and stops at the terminal event', async () => {
    const urls: string[] = [];
    const responses = [
      stream([snapshot(2), text(1, 'Hi'), end(2), event(3, { kind: 'text_delta', stepNumber: 1, text: ' there' })]),
      new Response(JSON.stringify({ error: 'unavailable' }), { status: 503 }),
      stream([event(3, { kind: 'text_delta', stepNumber: 1, text: 'dup' }), event(4, { kind: 'run_completed', outcome: 'completed' })]),
    ];
    const delays: number[] = [];
    const states: string[] = [];
    const view = await watchRun(scope, 'run', () => {}, new AbortController().signal, {
      fetch: async (input) => {
        urls.push(String(input));
        return responses.shift()!;
      },
      delay: async (milliseconds) => {
        delays.push(milliseconds);
      },
      random: () => 1,
      onConnection: (state) => states.push(state),
    });
    expect(urls).toEqual(['/web-api/ai/runs/run/events', '/web-api/ai/runs/run/events?after=3', '/web-api/ai/runs/run/events?after=3']);
    // The failed connection delivered nothing, so the next delay doubles.
    expect([answer(view), view.outcome, delays]).toEqual(['Hi there', 'completed', [500, 1_000]]);
    expect(states).toEqual(['connecting', 'open', 'reconnecting', 'open']);
  });

  it('jitters each delay between half and all of the backoff, up to 15 seconds', async () => {
    const delays: number[] = [];
    let calls = 0;
    const draws = [0, 1, 0.5];
    await watchRun(scope, 'run', () => {}, new AbortController().signal, {
      fetch: async () =>
        ++calls < 8 ? new Response(null, { status: 503 }) : stream([snapshot(1, { status: 'terminal', outcome: 'completed' }), end(1)]),
      delay: async (milliseconds) => {
        delays.push(milliseconds);
      },
      random: () => draws[delays.length % 3],
    });
    expect(delays).toEqual([250, 1_000, 1_500, 2_000, 8_000, 11_250, 7_500]);
  });

  it('reconnects from its cursor when a heartbeat reports events it did not deliver', async () => {
    const urls: string[] = [];
    const heartbeat = (last: number): BrowserAgentRunFrame => ({ kind: 'heartbeat', lastCommittedSequence: last });
    const responses = [
      stream([snapshot(2), end(2), heartbeat(2), event(3, { kind: 'text_delta', stepNumber: 1, text: 'A' }), heartbeat(5)], false),
      stream([event(4, { kind: 'text_delta', stepNumber: 1, text: 'B' }), event(5, { kind: 'run_completed', outcome: 'completed' })]),
    ];
    const view = await watchRun(scope, 'run', () => {}, new AbortController().signal, {
      fetch: async (input) => {
        urls.push(String(input));
        return responses.shift()!;
      },
      delay: async () => {},
    });
    expect(urls).toEqual(['/web-api/ai/runs/run/events', '/web-api/ai/runs/run/events?after=3']);
    expect([answer(view), view.outcome]).toEqual(['AB', 'completed']);
  });

  it('starts again from a snapshot after a gap', async () => {
    const urls: string[] = [];
    const responses = [
      stream([snapshot(2), end(2), event(4, { kind: 'state_changed', status: 'running' })], false),
      stream([snapshot(4, { status: 'terminal', outcome: 'failed' }), end(4)]),
    ];
    const view = await watchRun(scope, 'run', () => {}, new AbortController().signal, {
      fetch: async (input) => {
        urls.push(String(input));
        return responses.shift()!;
      },
      delay: async () => {},
    });
    expect(urls).toEqual(['/web-api/ai/runs/run/events', '/web-api/ai/runs/run/events']);
    expect(view.outcome).toBe('failed');
  });

  it('ends with the failure of a refused watch', async () => {
    const refused = watchRun(scope, 'run', () => {}, new AbortController().signal, {
      fetch: async () => new Response(JSON.stringify({ error: 'not_found', message: 'The run does not exist.' }), { status: 404 }),
      delay: async () => {},
    });
    await expect(refused).rejects.toBeInstanceOf(BrowserError);
    await expect(refused).rejects.toMatchObject({ status: 404, code: 'not_found' });
  });

  it('ends when its security scope ends, without retrying', async () => {
    const lifetime = new AbortController();
    let calls = 0;
    const watching = watchRun(scopeOf(lifetime), 'run', () => {}, new AbortController().signal, {
      fetch: async () => {
        calls++;
        lifetime.abort(new DOMException('changed', 'AbortError'));
        return new Response(null, { status: 503 });
      },
      delay: async () => {},
    });
    await expect(watching).rejects.toThrow();
    expect(calls).toBe(1);
  });

  it('ends at an unreadable frame instead of reconnecting into it', async () => {
    let calls = 0;
    const watching = watchRun(scope, 'run', () => {}, new AbortController().signal, {
      fetch: async () => {
        calls++;
        return new Response('event: snapshot\ndata: {oops\n\n');
      },
      delay: async () => {},
    });
    await expect(watching).rejects.toMatchObject({ code: 'invalid_frame' });
    expect(calls).toBe(1);
  });

  it('closes the subscription when its signal aborts', async () => {
    const controller = new AbortController();
    const watching = watchRun(scope, 'run', () => controller.abort(new DOMException('closed', 'AbortError')), controller.signal, {
      fetch: async (_, init) => {
        const response = stream([snapshot(1), end(1)], false);
        init?.signal?.addEventListener('abort', () => {});
        return response;
      },
      delay: (_, signal) => new Promise((_, reject) => signal.addEventListener('abort', () => reject(signal.reason))),
    });
    await expect(watching).rejects.toMatchObject({ name: 'AbortError' });
  });
});
