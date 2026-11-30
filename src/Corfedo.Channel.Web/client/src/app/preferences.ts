import { useCallback, useSyncExternalStore } from 'react';

/*
 * Local UI preferences (theme, sidebar state, last chosen view such as an MCP client, dismissed prompts).
 * Preferences use a global key unless they belong to one actor, in which case the key includes the actor ID.
 * Values are short strings; nothing secret or tenant-identifying is stored here, and nothing is written until the
 * user makes a choice.
 */
const prefix = 'corfedo:';
const listeners = new Set<() => void>();
const notify = () => listeners.forEach((listener) => listener());
const subscribe = (listener: () => void) => {
  listeners.add(listener);
  const storage = (event: StorageEvent) => {
    if (event.key === null || event.key.startsWith(prefix)) listener();
  };
  window.addEventListener('storage', storage);
  return () => {
    listeners.delete(listener);
    window.removeEventListener('storage', storage);
  };
};

export function preferenceKey(name: string, actorId?: string) {
  return prefix + (actorId ? `${actorId}:` : '') + name;
}

export function readPreference(key: string) {
  try {
    return localStorage.getItem(key);
  } catch {
    return null;
  }
}

/** Stores a value, or removes the key when the value is the default (null). */
export function writePreference(key: string, value: string | null) {
  try {
    if (value === null) localStorage.removeItem(key);
    else localStorage.setItem(key, value);
  } catch {
    /* storage unavailable */
  }
  notify();
}

export function usePreference(key: string): [string | null, (value: string | null) => void] {
  const value = useSyncExternalStore(
    subscribe,
    () => readPreference(key),
    () => null,
  );
  const set = useCallback((next: string | null) => writePreference(key, next), [key]);
  return [value, set];
}
