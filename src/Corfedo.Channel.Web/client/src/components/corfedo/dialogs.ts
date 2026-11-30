import { useEffect, useRef, useState } from 'react';

/**
 * Gives focus back, once the component unmounts, to the element that had it when the component mounted. The dialog shells use it, since a
 * dialog opened without a Radix trigger has no target for its own focus return; nothing is focused when that element has left the page.
 */
export function useReturnFocus() {
  const [opener] = useState(() => (document.activeElement instanceof HTMLElement ? document.activeElement : null));
  useEffect(
    () => () => {
      requestAnimationFrame(() => {
        if (opener?.isConnected) opener.focus();
      });
    },
    [opener],
  );
}

/**
 * The dialog a page shows: `open` shows one from a button, `choose` from a ⋯ menu item, whose dialog opens once the menu has closed and
 * returned focus to its trigger (`menuClosed` goes on the menu's `onCloseAutoFocus`), so the dialog gives focus back to that trigger.
 */
export function useDialog<T>() {
  const [shown, setShown] = useState<T | null>(null);
  const chosen = useRef<T | null>(null);
  return {
    shown,
    open: (next: T) => setShown(next),
    close: () => setShown(null),
    choose: (next: T) => {
      chosen.current = next;
    },
    menuClosed: () => {
      if (chosen.current !== null) {
        setShown(chosen.current);
        chosen.current = null;
      }
    },
  };
}
