import { createContext, useCallback, useContext, useEffect, useMemo, useRef, type MouseEvent, type ReactNode } from 'react';
import { useNavigate, useRouter, useRouterState } from '@tanstack/react-router';
import { PreviewAside } from './PreviewAside';

/** An item the in-panel history returns to: its reference token and the panel's scroll position when it was left. */
export type PreviewEntry = { token: string; scroll: number };
const historyLimit = 20;
const scrollContainer = '[data-preview-scroll]';

/**
 * The in-panel history after following `next` from the shown item at its scroll position: the shown item is kept for Back, up to the
 * last 20. Following the shown item changes nothing.
 */
export function followed(trail: PreviewEntry[], shown: string | undefined, scroll: number, next: string): PreviewEntry[] {
  if (!shown || next === shown) return trail;
  return [...trail, { token: shown, scroll }].slice(-historyLimit);
}

/**
 * A page's preview: the visible item is the `preview` search parameter and the
 * items Back returns to are the `previewTrail` of the page's browser history entry, so reload and Back then Forward restore both. Every
 * change replaces the history entry, so browser Back leaves the page.
 */
export type Preview = {
  token?: string;
  /** The item the investigation started from, which the page marks as selected. */
  origin?: string;
  /** Opens an item from outside the panel, starting a new investigation. */
  start: (token: string) => void;
  /** Opens an item from inside the panel, keeping the shown one for Back. */
  follow: (token: string) => void;
  back?: () => void;
  close: () => void;
  /** The page's URL with the item in its preview. */
  href: (token: string) => string;
  /** The element holding the shown item, for its scroll position. */
  panel: React.RefObject<HTMLDivElement | null>;
  /** The item and scroll position Back is restoring. */
  restoring: React.RefObject<PreviewEntry | undefined>;
};

export function usePreview(token: string | undefined): Preview {
  const navigate = useNavigate();
  const router = useRouter();
  const trail = useRouterState({ select: (state) => state.location.state.previewTrail });
  const panel = useRef<HTMLDivElement>(null);
  const restoring = useRef<PreviewEntry | undefined>(undefined);
  const show = useCallback(
    (next: string | undefined, entries: PreviewEntry[] | undefined) =>
      navigate({
        to: '.',
        replace: true,
        resetScroll: false,
        search: ((previous: Record<string, unknown>) => ({ ...previous, preview: next })) as never,
        state: (previous) => ({ ...previous, previewTrail: entries?.length ? entries : undefined }),
      }),
    [navigate],
  );
  return useMemo(() => {
    const entries = trail ?? [];
    const scroll = () => panel.current?.querySelector<HTMLElement>(scrollContainer)?.scrollTop ?? 0;
    const previous = entries.at(-1);
    return {
      token,
      panel,
      restoring,
      origin: entries[0]?.token ?? token,
      start: (next) => void show(next, undefined),
      follow: (next) => {
        if (next !== token) void show(next, followed(entries, token, scroll(), next));
      },
      back:
        previous &&
        (() => {
          restoring.current = previous;
          void show(previous.token, entries.slice(0, -1));
        }),
      close: () => void show(undefined, undefined),
      href: (next) =>
        router.buildLocation({ to: '.', search: ((current: Record<string, unknown>) => ({ ...current, preview: next })) as never }).href,
    };
  }, [token, trail, show, router]);
}

/** How a reference opens: in the page's preview, and whether it is inside the panel (following) or on the page (starting). */
type Opener = { open: (token: string) => void; href: (token: string) => string; inPanel: boolean };
const PreviewOpener = createContext<Opener | undefined>(undefined);
/** The preview that references on this part of the page open in; undefined on pages without a preview. */
export const usePreviewOpener = () => useContext(PreviewOpener);

/** Content of a page whose references start an investigation in `preview`. */
export function PreviewScope({ preview, children }: { preview: Preview; children: ReactNode }) {
  const value = useMemo(() => ({ open: preview.start, href: preview.href, inPanel: false }), [preview.start, preview.href]);
  return <PreviewOpener.Provider value={value}>{children}</PreviewOpener.Provider>;
}

/** What a rendered item needs from its panel: Back while there is history, and close. */
export type PanelControls = { onBack?: () => void; onClose: () => void };

/**
 * The page's preview panel: renders the visible item by `render`, provides in-panel following to the references inside it and
 * restores an item's scroll position when Back returns to it, once its content is tall enough. `overlay` and `contentMinWidth` are
 * PreviewAside's.
 */
export function PreviewHost({
  preview,
  overlay = true,
  contentMinWidth,
  render,
}: {
  preview: Preview;
  overlay?: boolean | 'page';
  contentMinWidth?: number;
  render: (token: string, controls: PanelControls) => ReactNode;
}) {
  const { token, panel, restoring } = preview;
  const inside = useMemo(() => ({ open: preview.follow, href: preview.href, inPanel: true }), [preview.follow, preview.href]);
  useEffect(() => {
    const target = restoring.current;
    if (!target || target.token !== token) return;
    restoring.current = undefined;
    const until = performance.now() + 3000;
    let frame = 0;
    const step = () => {
      const element = panel.current?.querySelector<HTMLElement>(scrollContainer);
      if (element && element.scrollHeight - element.clientHeight >= target.scroll) {
        element.scrollTop = target.scroll;
        return;
      }
      if (performance.now() < until) frame = requestAnimationFrame(step);
    };
    frame = requestAnimationFrame(step);
    return () => cancelAnimationFrame(frame);
  }, [token, panel, restoring]);
  return (
    <PreviewAside overlay={overlay} contentMinWidth={contentMinWidth} token={token} onClose={preview.close}>
      {(shown) => (
        <PreviewOpener.Provider value={inside}>
          <div ref={panel} key={shown} className="h-full">
            {render(shown, { onBack: shown === token ? preview.back : undefined, onClose: preview.close })}
          </div>
        </PreviewOpener.Provider>
      )}
    </PreviewAside>
  );
}

/**
 * A reference that opens in the preview: a link to the page with that preview, so the browser can open it in a new tab, which a plain
 * click opens in place. Without a preview on the page it is plain content.
 */
export function PreviewLink({
  token,
  className,
  title,
  children,
}: {
  token: string;
  className?: string;
  title?: string;
  children: ReactNode;
}) {
  const opener = usePreviewOpener();
  if (!opener) return <span className={className}>{children}</span>;
  const click = (event: MouseEvent<HTMLAnchorElement>) => {
    if (event.defaultPrevented || event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    opener.open(token);
  };
  // A click on the page must not count as a click outside an open panel, which would close the item it opens.
  return (
    <a href={opener.href(token)} className={className} title={title} data-preview-keep onClick={click}>
      {children}
    </a>
  );
}
