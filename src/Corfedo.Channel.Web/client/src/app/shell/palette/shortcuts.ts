/*
 * Global keyboard shortcuts. None fires during an IME composition. `/` types a character,
 * so it is inactive while focus is in a text field; the palette chord types nothing and also works from one, such as the composer.
 */

type Key = Pick<
  KeyboardEvent,
  'key' | 'keyCode' | 'isComposing' | 'altKey' | 'ctrlKey' | 'metaKey' | 'shiftKey' | 'target' | 'defaultPrevented'
>;

/** Whether the platform's command modifier is ⌘ rather than Ctrl. */
export const apple = typeof navigator !== 'undefined' && /Mac|iPhone|iPad/.test(navigator.platform);
/** The palette chord as the platform names it. */
export const paletteKeys = apple ? '⌘ K' : 'Ctrl K';

/** Whether focus is in a field that takes typed text. */
export function typing(target: EventTarget | null) {
  return !!(target as Partial<Element> | null)?.closest?.(
    'input, textarea, select, [contenteditable="true"], [contenteditable=""], .cm-editor',
  );
}

const composing = (event: Key) => event.isComposing || event.keyCode === 229;

/** Ctrl K, or ⌘ K on Apple platforms. */
export function opensPalette(event: Key, onApple = apple) {
  return (
    !composing(event) &&
    !event.altKey &&
    !event.shiftKey &&
    event.key.toLowerCase() === 'k' &&
    (onApple ? event.metaKey && !event.ctrlKey : event.ctrlKey && !event.metaKey)
  );
}

/** `/` outside text fields, which focuses the page's primary input. */
export function focusesPrimaryInput(event: Key) {
  return (
    !composing(event) &&
    !event.defaultPrevented &&
    event.key === '/' &&
    !event.altKey &&
    !event.ctrlKey &&
    !event.metaKey &&
    !typing(event.target)
  );
}
