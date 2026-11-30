import { createContext, useContext, useEffect, useRef, useState } from 'react';

/** Content farther than this from the visible part of the thread unmounts; content that comes this near mounts again. */
const mountedMargin = '200% 0px';

/** Reports whether watched elements are near the visible part of a scrolling root, through one observer. */
export class NearView {
  private readonly callbacks = new Map<Element, (near: boolean) => void>();
  private observer?: IntersectionObserver;
  constructor(private readonly root: () => Element | null) {}

  watch(element: Element, onChange: (near: boolean) => void) {
    // Created on the first watch, which runs after the root is attached.
    this.observer ??= new IntersectionObserver(
      (entries) => {
        for (const entry of entries) this.callbacks.get(entry.target)?.(entry.isIntersecting);
      },
      { root: this.root(), rootMargin: mountedMargin },
    );
    this.callbacks.set(element, onChange);
    this.observer.observe(element);
    return () => {
      this.callbacks.delete(element);
      this.observer?.unobserve(element);
    };
  }

  disconnect() {
    this.observer?.disconnect();
  }
}

export const NearViewContext = createContext<NearView | undefined>(undefined);

/** Whether the element holds keyboard focus or part of the text selection. */
function holds(element: Element) {
  if (element.contains(document.activeElement)) return true;
  const selection = document.getSelection();
  return !!selection && !selection.isCollapsed && selection.rangeCount > 0 && selection.getRangeAt(0).intersectsNode(element);
}

/**
 * Unmounts an element's content while it is far from the view, keeping its last rendered height so the thread's scroll height does not
 * change. Content that is `kept`, focused or selected stays mounted. Returns the ref for the element and the height to hold while its
 * content is unmounted, or undefined while it is mounted.
 */
export function useUnloading<T extends HTMLElement>(kept: boolean) {
  const nearView = useContext(NearViewContext);
  const ref = useRef<T>(null);
  const [held, setHeld] = useState<number>();
  useEffect(() => {
    const element = ref.current;
    if (!nearView || !element || kept) return;
    return nearView.watch(element, (near) => {
      if (near) setHeld(undefined);
      // Measured while the content is still mounted, so the space it leaves is exactly its size.
      else if (!holds(element)) setHeld(element.getBoundingClientRect().height);
    });
  }, [nearView, kept]);
  return { ref, held: kept ? undefined : held };
}
