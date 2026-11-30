import { useCallback, useEffect, useLayoutEffect, useRef, useState, type ReactNode } from 'react';
import { DownloadIcon, Maximize2Icon, ScanIcon, WorkflowIcon, ZoomInIcon, ZoomOutIcon } from 'lucide-react';
import { useTheme } from '../../app/theme';
import { CopyButton, SyntaxBlock } from './CodeSnippet';
import { ContextAction } from './Context';
import { addSelectionRings, DiagramTooLarge, fitDiagram, renderDiagram, zoomLimits, type RenderedDiagram } from '@/lib/diagrams/mermaid';
import { Button } from '@/components/ui/button';
import { Dialog, DialogContent, DialogDescription, DialogHeader, DialogTitle } from '@/components/ui/dialog';
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip';
import { cn } from '@/lib/utils';

type DiagramState =
  { status: 'rendering' } | { status: 'ready'; diagram: RenderedDiagram } | { status: 'too-large' } | { status: 'error'; message: string };

function IconAction({ label, children }: { label: string; children: ReactNode }) {
  return (
    <Tooltip>
      <TooltipTrigger asChild>{children}</TooltipTrigger>
      <TooltipContent>{label}</TooltipContent>
    </Tooltip>
  );
}

/**
 * A Mermaid diagram from a completed message: rendered in the application theme with zoom, pan, Source, Copy source,
 * Download SVG and Fullscreen. Malformed diagrams show their source with the error; oversized or slow ones show their
 * source and can be rendered without limits in fullscreen. Selecting a node offers "Ask Corfedo" when `onAsk` is
 * given; it receives the diagram's title and the node's label.
 */
export function MermaidDiagram({ source, title, onAsk }: { source: string; title: string; onAsk?: (title: string, node: string) => void }) {
  const dark = useTheme().resolved === 'dark';
  const [state, setState] = useState<DiagramState>({ status: 'rendering' });
  const [showSource, setShowSource] = useState(false);
  const [fullscreen, setFullscreen] = useState(false);
  useEffect(() => {
    let live = true;
    setState({ status: 'rendering' });
    renderDiagram(source, dark).then(
      (diagram) => {
        if (live) setState({ status: 'ready', diagram });
      },
      (error: unknown) => {
        if (live)
          setState(
            error instanceof DiagramTooLarge
              ? { status: 'too-large' }
              : { status: 'error', message: error instanceof Error ? error.message : String(error) },
          );
      },
    );
    return () => {
      live = false;
    };
  }, [source, dark]);

  const ready = state.status === 'ready' ? state.diagram : undefined;
  const large = state.status === 'too-large';
  const download = () => {
    if (!ready) return;
    const url = URL.createObjectURL(new Blob([ready.markup], { type: 'image/svg+xml' }));
    const link = Object.assign(document.createElement('a'), {
      href: url,
      download: `${title.toLowerCase().replace(/[^a-z0-9]+/g, '-')}.svg`,
    });
    link.click();
    setTimeout(() => URL.revokeObjectURL(url));
  };

  return (
    <figure className="min-w-0 overflow-hidden rounded-lg border border-frame-border bg-card shadow-frame">
      <figcaption className="flex h-9 items-center gap-2 border-b bg-muted pr-1 pl-3">
        <WorkflowIcon className="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
        <span className="min-w-0 flex-1 truncate text-sm font-medium">{title}</span>
        {ready && (
          <Button
            variant="ghost"
            size="sm"
            className="text-muted-foreground"
            aria-pressed={showSource}
            onClick={() => setShowSource(!showSource)}
          >
            {showSource ? 'Diagram' : 'Source'}
          </Button>
        )}
        <IconAction label="Copy source">
          <CopyButton iconOnly label="Copy source" text={source} />
        </IconAction>
        <IconAction label="Download SVG">
          <Button
            variant="ghost"
            size="icon-sm"
            className="text-muted-foreground"
            aria-label="Download SVG"
            disabled={!ready}
            onClick={download}
          >
            <DownloadIcon />
          </Button>
        </IconAction>
        <IconAction label="Fullscreen">
          <Button
            variant="ghost"
            size="icon-sm"
            className="text-muted-foreground"
            aria-label="Fullscreen"
            disabled={!ready && !large}
            onClick={() => setFullscreen(true)}
          >
            <Maximize2Icon />
          </Button>
        </IconAction>
      </figcaption>
      {state.status === 'rendering' && <p className="px-3 py-8 text-center text-xs text-muted-foreground">Rendering diagram…</p>}
      {large && (
        <p className="flex items-center gap-2 px-3 pt-2.5 text-xs text-muted-foreground">
          Diagram too large to show here
          <Button variant="link" size="sm" className="h-auto p-0 text-xs" onClick={() => setFullscreen(true)}>
            Show in fullscreen
          </Button>
        </p>
      )}
      {state.status === 'error' && <p className="px-3 pt-2.5 text-xs whitespace-pre-wrap text-danger">{state.message}</p>}
      {ready && !showSource ? (
        <DiagramView diagram={ready} title={title} onAsk={onAsk} />
      ) : (
        state.status !== 'rendering' && <SyntaxBlock code={source} language="mermaid" />
      )}
      {(ready || large) && (
        <Dialog open={fullscreen} onOpenChange={setFullscreen}>
          <DialogContent className="flex h-[calc(100dvh-4rem)] max-w-[calc(100vw-4rem)] flex-col sm:max-w-[calc(100vw-4rem)]">
            <DialogHeader>
              <DialogTitle>{title}</DialogTitle>
              <DialogDescription className="sr-only">Diagram in full screen</DialogDescription>
            </DialogHeader>
            {ready ? (
              <DiagramView diagram={ready} title={title} onAsk={onAsk} fill className={fullscreenFrame} />
            ) : (
              <UnlimitedDiagram source={source} dark={dark} title={title} onAsk={onAsk} />
            )}
          </DialogContent>
        </Dialog>
      )}
    </figure>
  );
}

const fullscreenFrame = 'min-h-0 flex-1 overflow-hidden rounded-md border border-frame-border';

/** A diagram over the inline limits, rendered without them when the reader opens it in fullscreen. */
function UnlimitedDiagram({
  source,
  dark,
  title,
  onAsk,
}: {
  source: string;
  dark: boolean;
  title: string;
  onAsk?: (title: string, node: string) => void;
}) {
  const [state, setState] = useState<DiagramState>({ status: 'rendering' });
  useEffect(() => {
    let live = true;
    setState({ status: 'rendering' });
    renderDiagram(source, dark, true).then(
      (diagram) => {
        if (live) setState({ status: 'ready', diagram });
      },
      (error: unknown) => {
        if (live) setState({ status: 'error', message: error instanceof Error ? error.message : String(error) });
      },
    );
    return () => {
      live = false;
    };
  }, [source, dark]);
  if (state.status === 'ready') return <DiagramView diagram={state.diagram} title={title} onAsk={onAsk} fill className={fullscreenFrame} />;
  return (
    <p
      className={cn(
        'flex-1 py-8 text-center text-xs',
        state.status === 'error' ? 'whitespace-pre-wrap text-danger' : 'text-muted-foreground',
      )}
    >
      {state.status === 'error' ? state.message : 'Rendering diagram…'}
    </p>
  );
}

/** A diagram of a message that is still streaming: it renders once the message completes, and its source can be read meanwhile. */
export function PreparingDiagram({ source }: { source: string }) {
  return (
    <figure className="min-w-0 overflow-hidden rounded-lg border border-frame-border bg-card shadow-frame">
      <figcaption className="flex h-9 items-center gap-2 border-b bg-muted pr-1 pl-3">
        <WorkflowIcon className="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
        <span className="min-w-0 flex-1 truncate text-sm font-medium">Diagram</span>
      </figcaption>
      <details className="group">
        <summary className="cursor-pointer list-none px-3 py-8 text-center text-xs text-muted-foreground">
          Preparing diagram… <span className="underline">Source</span>
        </summary>
        <SyntaxBlock code={source} language="mermaid" />
      </details>
    </figure>
  );
}

const zoomStep = 1.25;
/** Pointer movement in pixels after which a press pans instead of selecting a node. */
const dragThreshold = 4;

type View = { scale: number; x: number; y: number };

/** The diagram node an event started in: events from the diagram's shadow root are retargeted to its container. */
const nodeOf = (event: Event) => {
  const origin = event.composedPath()[0];
  return origin instanceof Element ? (origin.closest<SVGGElement>('.node') ?? undefined) : undefined;
};

/**
 * One mounted copy of a rendered diagram that can be zoomed and panned, and whose nodes can be selected with the
 * pointer or keyboard. Inline, Ctrl/⌘ + wheel or a pinch zooms so the plain wheel keeps scrolling the conversation;
 * `fill` (fullscreen) zooms with the plain wheel. Dragging pans; `+`, `-` and `0` zoom in, out and fit.
 */
function DiagramView({
  diagram,
  title,
  onAsk,
  fill,
  className,
}: {
  diagram: RenderedDiagram;
  title: string;
  onAsk?: (title: string, node: string) => void;
  fill?: boolean;
  className?: string;
}) {
  const viewport = useRef<HTMLDivElement>(null);
  const stage = useRef<HTMLDivElement>(null);
  const drag = useRef<{ pointer: number; x: number; y: number; moved: boolean }>(undefined);
  const dragged = useRef(false);
  const fitted = useRef(true);
  const [size, setSize] = useState<{ width: number; height: number }>();
  const [view, setView] = useState<View>();
  const [height, setHeight] = useState<number>();
  const [dragging, setDragging] = useState(false);
  const [selected, setSelected] = useState<SVGGElement>();
  const selectable = !!onAsk;
  useLayoutEffect(() => {
    const svg = diagram.mount(stage.current!);
    // An image's children are hidden from assistive technology, so a diagram with selectable nodes is a group of buttons.
    svg.setAttribute('role', selectable ? 'group' : 'img');
    svg.setAttribute('aria-label', title);
    if (selectable)
      for (const node of svg.querySelectorAll<SVGGElement>('.node')) {
        node.setAttribute('tabindex', '0');
        node.setAttribute('role', 'button');
        node.setAttribute('aria-pressed', 'false');
        node.setAttribute('aria-label', node.textContent?.trim() ?? '');
      }
    if (selectable) addSelectionRings(svg);
    // The diagram is drawn at its natural size and scaled by the view transform.
    const box = svg.viewBox.baseVal;
    const { width, height } = box?.width ? box : svg.getBBox();
    svg.setAttribute('width', String(width));
    svg.setAttribute('height', String(height));
    svg.style.removeProperty('max-width');
    setSize({ width, height });
    setSelected(undefined);
  }, [diagram, title, selectable]);

  const fit = useCallback(() => {
    const element = viewport.current;
    if (!element || !size) return;
    const width = element.clientWidth;
    const { scale, height } = fitDiagram(size, width, fill ? { fill: element.clientHeight } : { windowHeight: window.innerHeight });
    fitted.current = true;
    if (!fill) setHeight(height);
    setView({ scale, x: (width - size.width * scale) / 2, y: (height - size.height * scale) / 2 });
  }, [size, fill]);
  useLayoutEffect(fit, [fit]);
  useEffect(() => {
    const observer = new ResizeObserver(() => {
      if (fitted.current) fit();
    });
    observer.observe(viewport.current!);
    return () => observer.disconnect();
  }, [fit]);

  /** Sets the scale from the current one, keeping `point` (viewport coordinates, the centre by default) in place. */
  const zoom = useCallback((next: (scale: number) => number, point?: { x: number; y: number }) => {
    const element = viewport.current!;
    const { x, y } = point ?? { x: element.clientWidth / 2, y: element.clientHeight / 2 };
    fitted.current = false;
    setSelected(undefined);
    setView((current) => {
      if (!current) return current;
      const scale = Math.min(zoomLimits.max, Math.max(zoomLimits.min, next(current.scale)));
      const ratio = scale / current.scale;
      return { scale, x: x - (x - current.x) * ratio, y: y - (y - current.y) * ratio };
    });
  }, []);
  // React's wheel listener is passive, so zooming registers its own to stop the page from scrolling.
  useEffect(() => {
    const element = viewport.current!;
    const wheel = (event: WheelEvent) => {
      if (!fill && !event.ctrlKey && !event.metaKey) return;
      event.preventDefault();
      const delta = event.deltaY * (event.deltaMode === WheelEvent.DOM_DELTA_LINE ? 16 : 1);
      const bounds = element.getBoundingClientRect();
      zoom((scale) => scale * Math.exp(-delta * 0.002), { x: event.clientX - bounds.left, y: event.clientY - bounds.top });
    };
    element.addEventListener('wheel', wheel, { passive: false });
    return () => element.removeEventListener('wheel', wheel);
  }, [fill, zoom]);

  useEffect(() => {
    selected?.setAttribute('aria-pressed', 'true');
    if (!selected) return;
    // A text selection offers its own action, so it replaces the selected node.
    const clear = (event: Event) => {
      if (event.type === 'pointerdown' && ((event.target as Element).closest('[data-context-action]') || nodeOf(event))) return;
      if (event.type === 'selectionchange' && document.getSelection()?.isCollapsed !== false) return;
      // The action moves away from its node on a scroll; focus on it goes back to the node instead of the page.
      if (document.activeElement?.closest('[data-context-action]')) selected.focus({ preventScroll: true });
      setSelected(undefined);
    };
    document.addEventListener('pointerdown', clear);
    document.addEventListener('scroll', clear, true);
    document.addEventListener('selectionchange', clear);
    return () => {
      selected.setAttribute('aria-pressed', 'false');
      document.removeEventListener('pointerdown', clear);
      document.removeEventListener('scroll', clear, true);
      document.removeEventListener('selectionchange', clear);
    };
  }, [selected]);

  // A node chosen with the keyboard moves focus to its action, which is not next to the node in the tab order.
  const [byKeyboard, setByKeyboard] = useState(false);
  const select = (event: Event, keyboard = false) => {
    const node = nodeOf(event);
    if (!selectable || !node || !stage.current?.shadowRoot?.contains(node)) return;
    // Selecting a node replaces a text selection and its action.
    document.getSelection()?.removeAllRanges();
    setByKeyboard(keyboard);
    setSelected(node === selected ? undefined : node);
  };
  const label = selected?.getAttribute('aria-label') ?? '';
  return (
    <div className={cn('group/diagram relative', className)}>
      <div
        ref={viewport}
        data-fill={fill || undefined}
        data-dragging={dragging || undefined}
        tabIndex={0}
        role="group"
        aria-label={title}
        aria-keyshortcuts="+ - 0"
        className={cn('corfedo-diagram relative overflow-hidden', fill && 'h-full')}
        style={{ height: fill ? undefined : height }}
        onPointerDown={(event) => {
          if (event.button === 0) drag.current = { pointer: event.pointerId, x: event.clientX, y: event.clientY, moved: false };
        }}
        onPointerMove={(event) => {
          const current = drag.current;
          if (current?.pointer !== event.pointerId) return;
          const [dx, dy] = [event.clientX - current.x, event.clientY - current.y];
          if (!current.moved) {
            if (Math.hypot(dx, dy) < dragThreshold) return;
            current.moved = true;
            fitted.current = false;
            event.currentTarget.setPointerCapture(event.pointerId);
            setDragging(true);
            setSelected(undefined);
          }
          [current.x, current.y] = [event.clientX, event.clientY];
          setView((view) => view && { ...view, x: view.x + dx, y: view.y + dy });
        }}
        onPointerUp={() => {
          dragged.current = !!drag.current?.moved;
          drag.current = undefined;
          setDragging(false);
        }}
        onPointerCancel={() => {
          drag.current = undefined;
          setDragging(false);
        }}
        onClick={(event) => {
          if (dragged.current) dragged.current = false;
          else select(event.nativeEvent);
        }}
        onKeyDown={(event) => {
          if (event.key === 'Enter' || event.key === ' ') {
            event.preventDefault();
            select(event.nativeEvent, true);
          } else if (event.key === 'Escape' && selected) {
            event.preventDefault();
            event.stopPropagation();
            setSelected(undefined);
          } else if (event.key === '+' || event.key === '=') zoom((scale) => scale * zoomStep);
          else if (event.key === '-') zoom((scale) => scale / zoomStep);
          else if (event.key === '0') {
            setSelected(undefined);
            fit();
          }
        }}
      >
        <div
          ref={stage}
          data-dragging={dragging || undefined}
          className="absolute top-0 left-0 origin-top-left"
          style={view && { transform: `translate(${view.x}px, ${view.y}px) scale(${view.scale})` }}
        />
      </div>
      <div
        className={cn(
          'absolute right-2 bottom-2 flex items-center gap-0.5 rounded-md border bg-card/90 p-0.5 shadow-xs transition-opacity',
          !fill &&
            'pointer-fine:opacity-0 pointer-fine:group-has-focus-visible/diagram:opacity-100 pointer-fine:group-hover/diagram:opacity-100',
        )}
      >
        <IconAction label="Zoom out">
          <Button
            variant="ghost"
            size="icon-sm"
            className="text-muted-foreground"
            aria-label="Zoom out"
            onClick={() => zoom((scale) => scale / zoomStep)}
          >
            <ZoomOutIcon />
          </Button>
        </IconAction>
        <IconAction label="Actual size">
          <Button
            variant="ghost"
            size="sm"
            className="w-12 px-0 text-xs text-muted-foreground tabular"
            aria-label="Actual size"
            onClick={() => zoom(() => 1)}
          >
            {view ? Math.round(view.scale * 100) : 100}%
          </Button>
        </IconAction>
        <IconAction label="Zoom in">
          <Button
            variant="ghost"
            size="icon-sm"
            className="text-muted-foreground"
            aria-label="Zoom in"
            onClick={() => zoom((scale) => scale * zoomStep)}
          >
            <ZoomInIcon />
          </Button>
        </IconAction>
        <IconAction label="Fit">
          <Button
            variant="ghost"
            size="icon-sm"
            className="text-muted-foreground"
            aria-label="Fit"
            onClick={() => {
              setSelected(undefined);
              fit();
            }}
          >
            <ScanIcon />
          </Button>
        </IconAction>
      </div>
      {selected && onAsk && (
        <ContextAction
          anchor={selected.getBoundingClientRect()}
          container={viewport.current?.closest<HTMLElement>('[role="dialog"]') ?? undefined}
          autoFocus={byKeyboard}
          onAsk={() => {
            onAsk(title, label);
            setSelected(undefined);
          }}
          onLeave={() => {
            selected.focus({ preventScroll: true });
            setSelected(undefined);
          }}
        />
      )}
    </div>
  );
}
