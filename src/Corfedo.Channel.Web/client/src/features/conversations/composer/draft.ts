import { useCallback, useState } from 'react';
import type { ContextReference } from '../../../components/corfedo/Context';

export type Draft = { text: string; references: ContextReference[] };
const empty: Draft = { text: '', references: [] };

// Drafts live for the tab's lifetime only: they are never written to browser storage and a reload loses them.
const drafts = new Map<string, Draft>();

/** The composer's draft for one thread (or the landing, `new`), kept in memory while the user moves between threads. */
export function useDraft(key: string) {
  const [draft, setDraft] = useState<Draft>(() => drafts.get(key) ?? empty);
  const update = useCallback(
    (next: (current: Draft) => Draft) =>
      setDraft((current) => {
        const value = next(current);
        if (value.text || value.references.length) drafts.set(key, value);
        else drafts.delete(key);
        return value;
      }),
    [key],
  );
  return {
    draft,
    setText: useCallback((text: string) => update((current) => ({ ...current, text })), [update]),
    editText: useCallback((edit: (text: string) => string) => update((current) => ({ ...current, text: edit(current.text) })), [update]),
    add: useCallback(
      (reference: ContextReference) => update((current) => ({ ...current, references: merge(current.references, [reference]) })),
      [update],
    ),
    remove: useCallback(
      (reference: ContextReference) =>
        update((current) => ({ ...current, references: current.references.filter((item) => item.source !== reference.source) })),
      [update],
    ),
    replace: useCallback((value: Draft) => update(() => value), [update]),
    restore: useCallback((returned: Draft) => update((current) => restoreDraft(current, returned)), [update]),
  };
}

const merge = (current: ContextReference[], added: ContextReference[]) => [
  ...current,
  ...added.filter((reference) => !current.some((item) => item.source === reference.source)),
];

/**
 * The draft after a message returns to the composer: its text and references, followed by anything typed or added since it was sent,
 * so neither is lost.
 */
export function restoreDraft(current: Draft, returned: Draft): Draft {
  const typed = current.text.trim() ? current.text : '';
  return {
    text: typed && returned.text ? `${returned.text}\n\n${typed}` : returned.text || typed,
    references: merge(returned.references, current.references),
  };
}
