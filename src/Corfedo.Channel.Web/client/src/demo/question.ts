import { useEffect } from 'react';
import { useRouter } from '@tanstack/react-router';
import type { Draft } from '../features/conversations/composer/draft';

/**
 * The message a visitor wrote before signing in for AI: its text and the references attached to it. It is kept in the tab's session
 * storage only across the sign-in redirect and handed to the landing's composer once, when the landing shows again in that tab.
 */
const key = 'corfedo-demo-question';

export function keepQuestion(draft: Draft) {
  try {
    sessionStorage.setItem(key, JSON.stringify(draft));
  } catch {
    /* Without storage the message is not kept. */
  }
}

/** The kept message, which is forgotten once taken. */
export function takeQuestion(): Draft | undefined {
  try {
    const value = sessionStorage.getItem(key);
    sessionStorage.removeItem(key);
    if (!value) return undefined;
    const { text, references } = JSON.parse(value) as Partial<Draft>;
    const draft = { text: typeof text === 'string' ? text : '', references: Array.isArray(references) ? references : [] };
    return draft.text || draft.references.length ? draft : undefined;
  } catch {
    return undefined;
  }
}

/**
 * Puts a kept message in the landing's history entry as its `ask` handoff. It goes through the router once the router runs: the
 * router's history replaces the state of an entry it has not seen yet, such as the page the sign-in returns to.
 */
export function useKeptQuestion() {
  const router = useRouter();
  useEffect(() => {
    const draft = takeQuestion();
    if (!draft) return;
    const { location } = router.state;
    router.history.replace(location.href, { ...location.state, ask: { question: draft.text || undefined, references: draft.references } });
  }, [router]);
}
