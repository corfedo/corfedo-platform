import { useEffect, useMemo, useRef, useState, type ReactNode, type RefObject } from 'react';
import { createPortal } from 'react-dom';
import { usePageFrame } from './PageFrame';
import { PreviewFullscreen } from './PreviewPanel';
import { ResizeHandle, usePanelWidth } from './ResizeHandle';
import { Sheet, SheetContent, SheetDescription, SheetTitle } from '@/components/ui/sheet';
import { cn } from '@/lib/utils';

const previewBounds = { initial: 560, min: 360, max: 960 };

/**
 * The bounds of a panel beside content that keeps at least `contentMinWidth` of a `rowWidth` wide row: the maximum
 * shrinks to leave the content its width, but never below the panel's minimum.
 */
export function previewBoundsBeside(rowWidth: number | undefined, contentMinWidth: number | undefined) {
  if (rowWidth === undefined || contentMinWidth === undefined) return previewBounds;
  return { ...previewBounds, max: Math.max(previewBounds.min, Math.min(previewBounds.max, rowWidth - contentMinWidth)) };
}

/** Whether the viewport is at least `width` pixels wide, following resizes. */
export function useMinWidth(width: number) {
  const query = `(min-width: ${width}px)`;
  const [matches, setMatches] = useState(() => window.matchMedia(query).matches);
  useEffect(() => {
    const media = window.matchMedia(query);
    const change = () => setMatches(media.matches);
    change();
    media.addEventListener('change', change);
    return () => media.removeEventListener('change', change);
  }, [query]);
  return matches;
}

/** The width of the element's parent while `enabled`, following resizes. */
function useParentWidth(element: RefObject<HTMLElement | null>, enabled: boolean) {
  const [width, setWidth] = useState<number>();
  useEffect(() => {
    const parent = element.current?.parentElement;
    if (!enabled || !parent) {
      setWidth(undefined);
      return;
    }
    const observer = new ResizeObserver(() => setWidth(parent.clientWidth));
    observer.observe(parent);
    return () => observer.disconnect();
  }, [element, enabled]);
  return width;
}

/**
 * The preview panel's place on a page: beside the content from
 * 1280 px, resizable and animating its width, otherwise a sheet. The last item stays rendered while the panel closes,
 * so it slides out instead of vanishing. `children` renders the item for a token.
 *
 * With `overlay` the wide panel floats over the right of a `relative` parent instead, clipped to it, so the content never
 * resizes or scrolls sideways; with `overlay="page"` it floats over the right of the shell's page area, for pages that area scrolls. Otherwise `contentMinWidth` keeps the content beside the panel at least that wide, down to
 * the panel's minimum width.
 * It stays non-modal: the light scrim behind it lets clicks through, and a click outside it closes it, except on elements marked `data-preview-keep` (items that select
 * another item, canvas controls); so does Escape anywhere on the page.
 *
 * The wide panel owns its fullscreen state, which ends when it closes, and returns focus to the control that opened the
 * shown item unless a click moved focus elsewhere. The sheet's dialog returns focus itself and has no fullscreen.
 */
export function PreviewAside({
  token,
  overlay = false,
  contentMinWidth,
  onClose,
  children,
}: {
  token: string | undefined;
  overlay?: boolean | 'page';
  contentMinWidth?: number;
  onClose: () => void;
  children: (token: string) => ReactNode;
}) {
  const wide = useMinWidth(1280);
  const aside = useRef<HTMLElement>(null);
  const rowWidth = useParentWidth(aside, wide && !overlay && contentMinWidth !== undefined);
  const bounds = useMemo(() => previewBoundsBeside(rowWidth, contentMinWidth), [rowWidth, contentMinWidth]);
  const stored = usePanelWidth('preview', previewBounds);
  const panel = { ...stored, width: Math.min(stored.width, bounds.max) };
  const [shown, setShown] = useState(token);
  if (token && token !== shown) setShown(token);
  const [fullscreen, setFullscreen] = useState(false);
  const pageFrame = usePageFrame();
  if (!token && fullscreen) setFullscreen(false);
  const close = useRef(onClose);
  close.current = onClose;

  // Safari does not focus clicked buttons, so the last control clicked outside the panel stands in for the focused one.
  const clicked = useRef<HTMLElement | null>(null);
  const opener = useRef<HTMLElement | null>(null);
  useEffect(() => {
    if (!wide) return;
    const record = (event: MouseEvent) => {
      const control = event.target instanceof Element ? event.target.closest<HTMLElement>('button, a[href], [tabindex]') : null;
      if (control && !aside.current?.contains(control)) clicked.current = control;
    };
    document.addEventListener('click', record, true);
    return () => document.removeEventListener('click', record, true);
  }, [wide]);
  useEffect(() => {
    if (!wide) return;
    if (token) {
      const active = document.activeElement;
      const candidate = active instanceof HTMLElement && active !== document.body ? active : clicked.current;
      if (candidate && !aside.current?.contains(candidate)) opener.current = candidate;
      return;
    }
    const element = opener.current;
    opener.current = null;
    // Focus inside the closed, inert panel falls back to the body, which browsers may do only after this frame.
    requestAnimationFrame(() => {
      const active = document.activeElement;
      if (element?.isConnected && (!active || active === document.body || aside.current?.contains(active))) element.focus();
    });
  }, [token, wide]);

  // React click events pass through portals (menus opened from the panel), so the capture marks those clicks as inside.
  const inside = useRef(false);
  const floating = overlay && wide && !!token;
  useEffect(() => {
    if (!floating) return;
    // A click that opens the panel from another page can still be bubbling when the panel mounts and adds this listener; only
    // clicks made while the panel is open count.
    const opened = performance.now();
    const click = (event: MouseEvent) => {
      if (event.timeStamp < opened) return;
      if (inside.current) {
        inside.current = false;
        return;
      }
      if (!(event.target instanceof Element) || !event.target.closest('[data-preview-keep]')) close.current();
    };
    const key = (event: KeyboardEvent) => {
      if (event.key === 'Escape' && !event.defaultPrevented) close.current();
    };
    document.addEventListener('click', click);
    document.addEventListener('keydown', key);
    return () => {
      document.removeEventListener('click', click);
      document.removeEventListener('keydown', key);
    };
  }, [floating]);

  if (!wide)
    return (
      <Sheet
        open={!!token}
        onOpenChange={(open) => {
          if (!open) onClose();
        }}
      >
        <SheetContent side="right" showCloseButton={false} className="w-full gap-0 bg-card p-0 sm:max-w-xl">
          <SheetTitle className="sr-only">Preview</SheetTitle>
          <SheetDescription className="sr-only">Preview of the selected item</SheetDescription>
          {token && children(token)}
        </SheetContent>
      </Sheet>
    );
  const resize = token && !fullscreen && (
    <ResizeHandle label="Resize preview" edge="start" width={panel.width} bounds={bounds} onResize={panel.setWidth} onReset={panel.reset} />
  );
  const content = shown && (
    <PreviewFullscreen.Provider value={{ fullscreen, setFullscreen }}>
      <div style={{ width: fullscreen || overlay ? undefined : panel.width }} className="h-full">
        {children(shown)}
      </div>
    </PreviewFullscreen.Provider>
  );
  // The closed panel waits just past the parent's right edge; the clip layer keeps it from widening any scroll container.
  // Over the page area it is rendered into the page frame, outside the scrolling content, so it stays in place while the page scrolls.
  if (overlay) {
    const floating = (
      <div className={cn('pointer-events-none absolute inset-0 overflow-clip', overlay === 'page' && 'z-30')}>
        {/* A light scrim sets the floating panel apart from the page; clicks pass through it, so they still close the panel or select another item. */}
        <div
          aria-hidden="true"
          className={cn(
            'absolute inset-0 z-30 bg-black/10 transition-opacity ease-out motion-reduce:transition-none dark:bg-black/30',
            token && !fullscreen ? 'opacity-100 duration-200' : 'opacity-0 duration-150',
          )}
        />
        <aside
          ref={aside}
          aria-label="Preview"
          inert={!token}
          data-overlay={token ? 'open' : undefined}
          onClickCapture={() => {
            inside.current = true;
          }}
          style={{ width: fullscreen ? undefined : panel.width }}
          className={cn(
            'pointer-events-auto bg-card transition-transform ease-out motion-reduce:transition-none',
            fullscreen ? 'fixed inset-0 z-40' : 'absolute inset-y-0 right-0 z-30 border-l border-frame-border shadow-xl',
            token ? 'translate-x-0 duration-200' : 'translate-x-full shadow-none duration-150',
          )}
          onTransitionEnd={() => {
            if (!token) setShown(undefined);
          }}
        >
          {resize}
          {content}
        </aside>
      </div>
    );
    return overlay === 'page' ? pageFrame.frame && createPortal(floating, pageFrame.frame) : floating;
  }
  return (
    <aside
      ref={aside}
      aria-label="Preview"
      inert={!token}
      style={{ width: fullscreen ? undefined : token ? panel.width : 0 }}
      className={cn(
        'h-full shrink-0 overflow-hidden bg-card transition-[width] ease-out motion-reduce:transition-none',
        fullscreen ? 'fixed inset-0 z-40' : 'relative',
        token ? 'border-l border-frame-border duration-200' : 'duration-150',
      )}
      onTransitionEnd={() => {
        if (!token) setShown(undefined);
      }}
    >
      {resize}
      {content}
    </aside>
  );
}
