import { createContext, useCallback, useContext, useEffect, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { useRouter, type ParsedLocation } from '@tanstack/react-router';

/** The page area of the shell: `frame` is the area that holds overlays, `scroller` the element that scrolls the page. */
type PageFrameElements = { frame: HTMLElement | null; scroller: HTMLElement | null };
const PageFrameContext = createContext<PageFrameElements>({ frame: null, scroller: null });

/** The shell's page area and the element that scrolls it, once mounted. */
export function usePageFrame() {
  return useContext(PageFrameContext);
}

/**
 * Where the element given `ref` starts in the page's scrolling content, for lists that render only their rows in view of the page
 * scroll. It moves when the content above the element changes height.
 */
export function useScrollMargin<T extends HTMLElement>() {
  const { scroller } = usePageFrame();
  const ref = useRef<T>(null);
  const [margin, setMargin] = useState(0);
  const measure = useCallback(() => {
    if (!scroller || !ref.current) return;
    const next = ref.current.getBoundingClientRect().top - scroller.getBoundingClientRect().top + scroller.scrollTop;
    setMargin((current) => (Math.abs(current - next) < 0.5 ? current : next));
  }, [scroller]);
  useLayoutEffect(measure);
  useEffect(() => {
    const content = scroller?.firstElementChild;
    if (!content) return;
    const observer = new ResizeObserver(measure);
    observer.observe(content);
    return () => observer.disconnect();
  }, [scroller, measure]);
  return { scroller, ref, margin };
}

/**
 * The space to leave before each rendered row of such a list, and after the last, so every row sits at its offset even when a row
 * kept rendered (the focused one) is far from the rows in view.
 */
export function rowGaps(items: readonly { start: number; end: number }[], margin: number, total: number) {
  let end = margin;
  const before = items.map((item) => {
    const gap = item.start - end;
    end = item.end;
    return Math.max(0, gap);
  });
  return { before, after: Math.max(0, total + margin - end) };
}

/**
 * The routed page in the shell: the remaining height under the shell's rows, and the
 * one scroll container of pages that scroll. Pages that fill it use `h-full` and mark their root `data-page-fill`; it is a size
 * container, so sticky panels size themselves with `cqh`. It keeps the scrollbar's space while a page is shorter than the window, so
 * pages keep one width whether they scroll or not; a page that fills it scrolls inside itself and gets that space. It is the main landmark `#main`, the skip link's target, so the keyboard scrolls it. The router resets it
 * to the top on navigation (`scrollToTopSelectors`); Back and Forward restore its position.
 */
export function PageFrame({ children }: { children: ReactNode }) {
  const [frame, setFrame] = useState<HTMLDivElement | null>(null);
  const [scroller, setScroller] = useState<HTMLElement | null>(null);
  useHistoryScroll(scroller);
  const elements = useMemo(() => ({ frame, scroller }), [frame, scroller]);
  return (
    <div ref={setFrame} className="relative min-h-0 flex-1">
      <main
        ref={setScroller}
        id="main"
        tabIndex={-1}
        className="@container-size h-full overflow-y-auto overscroll-y-none outline-none [scrollbar-gutter:stable] has-data-page-fill:[scrollbar-gutter:auto]"
      >
        <PageFrameContext.Provider value={elements}>{children}</PageFrameContext.Provider>
      </main>
    </div>
  );
}

const entryKey = (location: ParsedLocation) => location.state.__TSR_key ?? location.href;

/** Records the page's scroll position for each history entry it leaves and restores it when that entry is shown again. */
function useHistoryScroll(scroller: HTMLElement | null) {
  const router = useRouter();
  useEffect(() => {
    if (!scroller) return;
    const positions = new Map<string, number>();
    const leave = router.subscribe('onBeforeNavigate', ({ fromLocation }) => {
      if (fromLocation) positions.set(entryKey(fromLocation), scroller.scrollTop);
    });
    // Runs after the router's own reset to the top, which new entries keep.
    const show = router.subscribe('onRendered', ({ toLocation }) => {
      const top = positions.get(entryKey(toLocation));
      if (top !== undefined) scroller.scrollTop = top;
    });
    return () => {
      leave();
      show();
    };
  }, [router, scroller]);
}
