import { useCallback, useRef, useState } from 'react';
import type { BrowserAgentRunStart, BrowserAgentRunStarted } from '../../../api/generated';
import type { SecurityScope } from '../../../app/security';
import type { ContextReference } from '../../../components/corfedo/Context';
import { startRun } from '../data/queries';
import { conversationBusy, limitMessage, noProfile, otherSource, outgoing, profileUnavailable, sendFailure } from '../model';
import type { Draft } from './draft';

/** The sources a message may read: all the actor's sources, or only the selected repositories and saved contexts (a null name has no access now). */
export type SourceSelection = {
  mode: 'all' | 'only';
  repositories: { repositoryId: string; name?: string | null }[];
  contexts: { contextId: string; name?: string | null }[];
};

export type SendRequest = { text: string; references: ContextReference[]; profileId: string; sources: SourceSelection };

/** A message shown in the thread before its acknowledgement: sending, or sent with an unknown outcome that Retry resends. */
export type PendingMessage = { clientMessageId: string; request: SendRequest; state: 'sending' | 'unknown' };

/**
 * What one send attempt came to: the backend acknowledged it (`started`), refused it, a limit included, so the message returns to the
 * composer with the reason (`returned`), or no answer arrived and the message may have been stored (`unknown`).
 */
export type Delivery = { kind: 'started'; response: BrowserAgentRunStarted } | { kind: 'returned'; notice: string } | { kind: 'unknown' };

/** Sends one message of a conversation (none: the message starts one) under its client message ID. */
export async function deliver(
  start: (body: BrowserAgentRunStart) => Promise<BrowserAgentRunStarted>,
  conversationId: string | undefined,
  message: Pick<PendingMessage, 'clientMessageId' | 'request'>,
): Promise<Delivery> {
  const { request } = message;
  try {
    const response = await start({
      conversationId,
      clientMessageId: message.clientMessageId,
      profileId: request.profileId,
      ...outgoing(request.text, request.references),
      sources:
        request.sources.mode === 'all'
          ? { mode: 'all' }
          : {
              mode: 'only',
              repositoryIds: request.sources.repositories.map((item) => item.repositoryId),
              savedContextIds: request.sources.contexts.map((item) => item.contextId),
            },
    });
    if (response.outcome === 'limit_exceeded')
      return {
        kind: 'returned',
        notice: response.limit ? limitMessage(response.limit.scope, response.limit.resetsAt) : 'A monthly AI limit was reached.',
      };
    if (response.outcome === 'other_source') return { kind: 'returned', notice: otherSource };
    if (response.outcome === 'profile_unavailable') return { kind: 'returned', notice: profileUnavailable('send') };
    if (response.outcome === 'no_profile') return { kind: 'returned', notice: noProfile('send') };
    if (response.outcome === 'conversation_busy') return { kind: 'returned', notice: conversationBusy };
    if (response.outcome === 'client_message_conflict')
      return { kind: 'returned', notice: 'The message could not be sent. Send it again.' };
    return { kind: 'started', response };
  } catch (error) {
    return sendFailure(error) === 'refused'
      ? { kind: 'returned', notice: error instanceof Error ? error.message : 'The message could not be sent.' }
      : { kind: 'unknown' };
  }
}

/**
 * Sends messages of one conversation. Each send gets a client message ID; the composer empties as the message appears as "Sending". A
 * refusal or a spending limit returns the message to the composer with the reason; a send without an answer stays in the thread, and
 * Retry resends it with the same client message ID, so the backend returns the stored message and run.
 */
export function useSender(
  scope: SecurityScope,
  conversationId: string | undefined,
  restore: (draft: Draft) => void,
  started: (response: BrowserAgentRunStarted, request: SendRequest) => Promise<void> | void,
) {
  const [pending, setPending] = useState<PendingMessage>();
  const [notice, setNotice] = useState<string>();
  const busy = useRef(false);

  const submit = useCallback(
    async (message: PendingMessage) => {
      if (busy.current) return;
      busy.current = true;
      setPending({ ...message, state: 'sending' });
      setNotice(undefined);
      try {
        const delivery = await deliver((body) => startRun(scope, body), conversationId, message);
        if (scope.signal.aborted) return;
        if (delivery.kind === 'started') {
          // The message is stored; a failed reload after it shows in the thread's own state.
          try {
            await started(delivery.response, message.request);
          } catch {
            /* reported by the thread query */
          }
          setPending(undefined);
        } else if (delivery.kind === 'returned') {
          setPending(undefined);
          restore({ text: message.request.text, references: message.request.references });
          setNotice(delivery.notice);
        } else setPending({ ...message, state: 'unknown' });
      } finally {
        busy.current = false;
      }
    },
    [scope, conversationId, restore, started],
  );

  const send = useCallback((request: SendRequest) => submit({ clientMessageId: crypto.randomUUID(), request, state: 'sending' }), [submit]);
  const retry = useCallback(() => {
    if (pending) void submit(pending);
  }, [pending, submit]);
  return { pending, notice, clearNotice: useCallback(() => setNotice(undefined), []), send, retry };
}
