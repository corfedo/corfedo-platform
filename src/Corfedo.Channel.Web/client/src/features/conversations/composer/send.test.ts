import { describe, expect, it } from 'vitest';
import type { BrowserAgentRunStart, BrowserAgentRunStarted } from '../../../api/generated';
import { BrowserError } from '../../../api/http';
import { repositoryReference } from '../../../components/corfedo/Context';
import { restoreDraft } from './draft';
import { deliver, type SendRequest } from './send';

const request: SendRequest = {
  text: 'Who calls Evaluate?',
  references: [repositoryReference('github.com/acme/pricing', '7')],
  profileId: 'p1',
  sources: {
    mode: 'only',
    repositories: [{ repositoryId: '7', name: 'github.com/acme/pricing' }],
    contexts: [{ contextId: 'c1', name: 'Backend' }],
  },
};

/** A start that records each body and answers with the next scripted result. */
function fakeStart(...results: (BrowserAgentRunStarted | Error)[]) {
  const bodies: BrowserAgentRunStart[] = [];
  const start = async (body: BrowserAgentRunStart) => {
    bodies.push(body);
    const result = results.shift()!;
    if (result instanceof Error) throw result;
    return result;
  };
  return { start, bodies };
}

describe('deliver', () => {
  it('sends the typed text, references and restriction under the client message ID', async () => {
    const started: BrowserAgentRunStarted = { outcome: 'started', conversationId: 'c1', messageId: 'm1', runId: 'r1' };
    const { start, bodies } = fakeStart(started);
    expect(await deliver(start, 'c1', { clientMessageId: 'k1', request })).toEqual({ kind: 'started', response: started });
    expect(bodies).toEqual([
      {
        conversationId: 'c1',
        clientMessageId: 'k1',
        profileId: 'p1',
        text: 'Who calls Evaluate?',
        contextReferences: [request.references[0].target],
        sources: { mode: 'only', repositoryIds: ['7'], savedContextIds: ['c1'] },
      },
    ]);
  });

  it('returns refusals and limits to the composer and keeps an unanswered send for Retry with the same ID', async () => {
    const { start, bodies } = fakeStart(
      new Error('Failed to fetch'),
      new BrowserError(400, 'invalid_argument', 'Remove the sources you no longer have access to.'),
      { outcome: 'limit_exceeded', limit: { scope: 'actor', resetsAt: '2026-11-01T00:00:00Z' } },
      new BrowserError(503, 'unavailable', 'Down'),
      { outcome: 'other_source' },
      { outcome: 'profile_unavailable' },
      { outcome: 'conversation_busy' },
    );
    const message = { clientMessageId: 'k1', request: { ...request, sources: { mode: 'all' as const, repositories: [], contexts: [] } } };
    expect(await deliver(start, undefined, message)).toEqual({ kind: 'unknown' });
    expect(await deliver(start, undefined, message)).toEqual({
      kind: 'returned',
      notice: 'Remove the sources you no longer have access to.',
    });
    expect(await deliver(start, undefined, message)).toMatchObject({
      kind: 'returned',
      notice: expect.stringContaining('Your monthly AI limit was reached'),
    });
    expect(await deliver(start, undefined, message)).toEqual({ kind: 'unknown' });
    // A conversation that continues in Slack or through the API refuses the start.
    expect(await deliver(start, undefined, message)).toEqual({ kind: 'returned', notice: 'This conversation continues where it started.' });
    // A deleted profile, or one no longer available to the user, refuses the start.
    expect(await deliver(start, undefined, message)).toEqual({
      kind: 'returned',
      notice: 'Profile unavailable. Choose another profile to send.',
    });
    // An answer still in progress refuses the next message.
    expect(await deliver(start, undefined, message)).toEqual({
      kind: 'returned',
      notice: 'An answer is still in progress. Send again when it finishes.',
    });
    expect(bodies.map((body) => [body.clientMessageId, body.conversationId, body.sources])).toEqual(
      Array(7).fill(['k1', undefined, { mode: 'all' }]),
    );
  });
});

describe('restoreDraft', () => {
  const billing = repositoryReference('github.com/acme/billing', '8');
  it('returns the message to an empty composer as it was sent', () => {
    expect(restoreDraft({ text: '  ', references: [] }, { text: 'Why?', references: request.references })).toEqual({
      text: 'Why?',
      references: request.references,
    });
  });
  it('keeps what was typed and added since the send after the returned message, without duplicate references', () => {
    expect(
      restoreDraft(
        { text: 'And billing?', references: [billing, request.references[0]] },
        { text: 'Why?', references: request.references },
      ),
    ).toEqual({ text: 'Why?\n\nAnd billing?', references: [request.references[0], billing] });
  });
});
