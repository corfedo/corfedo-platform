import { useEffect, useSyncExternalStore } from 'react';
import { preferenceKey, readPreference, usePreference } from './preferences';

export type ThemeChoice = 'system' | 'light' | 'dark';
const key = preferenceKey('theme');
const dark = () => window.matchMedia('(prefers-color-scheme: dark)');

function choiceOf(value: string | null): ThemeChoice {
  return value === 'light' || value === 'dark' ? value : 'system';
}

/**
 * Applies the stored theme choice as `data-corfedo-theme` on the document element. The brand token CSS follows the
 * system setting when the attribute is absent, so the first paint is correct for system users without script.
 */
export function applyStoredTheme() {
  const choice = choiceOf(readPreference(key));
  if (choice === 'system') document.documentElement.removeAttribute('data-corfedo-theme');
  else document.documentElement.setAttribute('data-corfedo-theme', choice);
}

export function useTheme() {
  const [stored, store] = usePreference(key);
  const choice = choiceOf(stored);
  const systemDark = useSyncExternalStore(
    (listener) => {
      const query = dark();
      query.addEventListener('change', listener);
      return () => query.removeEventListener('change', listener);
    },
    () => dark().matches,
    () => false,
  );
  useEffect(applyStoredTheme, [choice]);
  const resolved: 'light' | 'dark' = choice === 'system' ? (systemDark ? 'dark' : 'light') : choice;
  return { choice, resolved, setChoice: (next: ThemeChoice) => store(next === 'system' ? null : next) };
}
