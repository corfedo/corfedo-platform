import { useEffect, useRef, useState } from 'react';
import { useRouter, useRouterState } from '@tanstack/react-router';
import type { ContextReference } from '../components/corfedo/Context';

/** What a new conversation starts with: its unsent text and its references. */
export type AskHandoff = { question?: string; references?: ContextReference[] };

/** The message the landing sent, which the new conversation's thread shows while it loads. */
export type SentHandoff = { conversationId: string; text: string; references: ContextReference[] };

/**
 * One-time data a page passes to the page it opens, in the history entry's state. The receiving page takes it once and it is removed
 * from the entry, so going back to the entry or reloading it does not deliver it again. State that describes the entry itself, such as
 * the search results page, is not a handoff and stays.
 */
export type Handoffs = {
  ask?: AskHandoff;
  sent?: SentHandoff;
  groupDeleted?: string;
  memberRemoved?: string;
  groupChanged?: string;
  serviceAccountCreated?: string;
  sourceDeleted?: string;
  repositoryDeleted?: string;
  providerAdded?: string;
  integrationInstalled?: string;
  finishAdding?: string;
  contextSaved?: string;
  contextDeleted?: string;
};

/**
 * Takes the handoff under `key`: `receive` runs once for each history entry that carries it, also when a new entry arrives while the
 * page stays shown, and the last value taken is returned.
 */
export function useHandoff<K extends keyof Handoffs>(key: K, receive?: (value: NonNullable<Handoffs[K]>) => void): Handoffs[K] {
  const router = useRouter();
  const state = useRouterState({ select: (router) => router.location.state });
  const entry = state.__TSR_key;
  const value: Handoffs[K] = state[key];
  const [taken, setTaken] = useState(value);
  const receiver = useRef(receive);
  useEffect(() => {
    receiver.current = receive;
  });
  const handled = useRef<string | undefined | null>(null);
  useEffect(() => {
    if (value === undefined || handled.current === entry) return;
    handled.current = entry;
    setTaken(value);
    receiver.current?.(value);
    const { location } = router.state;
    router.history.replace(location.href, { ...location.state, [key]: undefined });
  }, [entry, key, router, value]);
  return taken;
}
