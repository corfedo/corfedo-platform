import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  browserAgentRunTrace,
  browserConversation,
  browserConversations,
  browserListCodeTree,
  browserReadFile,
  browserStartAgentRun,
  type BrowserSession,
} from '../../api/generated';
import { BrowserError, browserClient, responseData } from '../../api/http';
import { exampleScope } from '../example/scope';
import { exampleConversationPrefix, exampleRunPrefix } from './example';

const session = { actorId: 'visitor', securityContext: 'session:1', antiforgeryToken: 'csrf', tenantId: 'demo' } as BrowserSession;

describe('example conversations', () => {
  const live = vi.fn<typeof fetch>();
  beforeEach(() => {
    browserClient.setConfig({ baseUrl: 'http://corfedo.test' });
    live.mockReset();
    vi.stubGlobal('fetch', live);
  });
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('lists the example conversations newest first and reads a thread without the Web API', async () => {
    const { client } = exampleScope(session, vi.fn());
    const list = await responseData(browserConversations({ client, query: { source: 'Web', limit: 20 } }));
    expect(list.conversations.length).toBeGreaterThan(4);
    expect(list.conversations.every((x) => x.conversationId.startsWith(exampleConversationPrefix))).toBe(true);
    const times = list.conversations.map((x) => Date.parse(x.lastActivityAt));
    expect(times).toEqual(times.toSorted((a, b) => b - a));
    expect(times[0]).toBeLessThan(Date.now());

    const thread = await responseData(browserConversation({ client, path: { conversationId: list.conversations[0]!.conversationId } }));
    const run = thread.messages.at(-1)!.runs.at(-1)!;
    expect(run.status).toBe('terminal');
    // Answers open their run's trace in the example scope, which the demo picks by the run ID's prefix.
    expect(run.runId.startsWith(exampleRunPrefix)).toBe(true);
    const trace = await responseData(browserAgentRunTrace({ client, path: { runId: run.runId } }));
    expect(trace.run.conversationId).toBe(thread.conversation.conversationId);
    expect(live).not.toHaveBeenCalled();
  });

  it('pages a thread backwards by ordinal', async () => {
    const { client } = exampleScope(session, vi.fn());
    const list = await responseData(browserConversations({ client }));
    const longest = (
      await Promise.all(
        list.conversations.map((x) => responseData(browserConversation({ client, path: { conversationId: x.conversationId } }))),
      )
    ).toSorted((a, b) => b.messages.length - a.messages.length)[0]!;
    expect(longest.messages.length).toBeGreaterThan(1);
    const latest = await responseData(
      browserConversation({ client, path: { conversationId: longest.conversation.conversationId }, query: { limit: 1 } }),
    );
    expect(latest.messages.map((x) => x.messageId)).toEqual([longest.messages.at(-1)!.messageId]);
    const earlier = await responseData(
      browserConversation({
        client,
        path: { conversationId: longest.conversation.conversationId },
        query: { before: latest.earlierBeforeOrdinal!, limit: 1 },
      }),
    );
    expect(earlier.messages.map((x) => x.messageId)).toEqual([longest.messages.at(-2)!.messageId]);
  });

  it('refuses a new message and reads sources from the live installation', async () => {
    const scope = exampleScope(session, vi.fn());
    await expect(
      responseData(browserStartAgentRun({ client: scope.client, body: { clientMessageId: 'm', text: 'q', profileId: 'p' } })),
    ).rejects.toSatisfy((error) => error instanceof BrowserError && error.status === 403);
    live.mockResolvedValue(
      new Response(JSON.stringify({ path: 'src/lib.rs' }), { status: 200, headers: { 'Content-Type': 'application/json' } }),
    );
    await responseData(browserReadFile({ client: scope.client, query: { repositoryId: '1', path: 'src/lib.rs' } }));
    expect(new URL((live.mock.calls[0]![0] as Request).url).pathname).toBe('/web-api/search/file');
    // A folder's listing is read from the live installation too.
    live.mockResolvedValue(
      new Response(JSON.stringify({ status: 'Found', entries: [] }), { status: 200, headers: { 'Content-Type': 'application/json' } }),
    );
    await responseData(browserListCodeTree({ client: scope.client, query: { repositoryId: '1', directory: 'src' } }));
    const forwarded = live.mock.calls[1]![0] as Request;
    expect([forwarded.method, new URL(forwarded.url).pathname, new URL(forwarded.url).searchParams.get('directory')]).toEqual([
      'GET',
      '/web-api/search/tree',
      'src',
    ]);
    expect(live).toHaveBeenCalledTimes(2);
  });
});
