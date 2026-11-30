import { useCallback, useRef } from 'react';
import { preferenceKey, usePreference } from '../../app/preferences';
import { cn } from '@/lib/utils';

type Bounds = { initial: number; min: number; max: number };

const clamp = (value: number, { min, max }: Bounds) => Math.round(Math.min(max, Math.max(min, value)));

/** A panel width in pixels, kept as a local preference and clamped to `bounds`; `reset` returns to the initial width. */
export function usePanelWidth(name: string, bounds: Bounds) {
  const [stored, store] = usePreference(preferenceKey(`${name}-width`));
  const width = stored && Number.isFinite(Number(stored)) ? clamp(Number(stored), bounds) : bounds.initial;
  const setWidth = useCallback((next: number) => store(String(clamp(next, bounds))), [store, bounds]);
  return { width, setWidth, reset: useCallback(() => store(null), [store]) };
}

/**
 * Vertical separator that resizes the panel on its `edge` side: drag with a pointer, or focus it and use the arrow keys
 * (Shift for larger steps). Double-click restores the initial width.
 */
export function ResizeHandle({
  label,
  edge,
  width,
  bounds,
  onResize,
  onReset,
  className,
}: {
  label: string;
  edge: 'start' | 'end';
  width: number;
  bounds: Bounds;
  onResize: (width: number) => void;
  onReset: () => void;
  className?: string;
}) {
  const drag = useRef<{ x: number; width: number } | null>(null);
  const direction = edge === 'end' ? 1 : -1;
  return (
    <div
      role="separator"
      aria-orientation="vertical"
      aria-label={label}
      tabIndex={0}
      aria-valuenow={width}
      aria-valuemin={bounds.min}
      aria-valuemax={bounds.max}
      onPointerDown={(event) => {
        if (event.button !== 0) return;
        event.currentTarget.setPointerCapture(event.pointerId);
        drag.current = { x: event.clientX, width };
        document.documentElement.dataset.resizing = '';
      }}
      onPointerMove={(event) => {
        if (drag.current) onResize(drag.current.width + (event.clientX - drag.current.x) * direction);
      }}
      onPointerUp={() => {
        drag.current = null;
        delete document.documentElement.dataset.resizing;
      }}
      onPointerCancel={() => {
        drag.current = null;
        delete document.documentElement.dataset.resizing;
      }}
      onDoubleClick={onReset}
      onKeyDown={(event) => {
        const step = event.shiftKey ? 64 : 16;
        if (event.key === 'ArrowLeft') onResize(width - step * direction);
        else if (event.key === 'ArrowRight') onResize(width + step * direction);
        else return;
        event.preventDefault();
      }}
      className={cn(
        'group/resize absolute inset-y-0 z-20 w-3 cursor-col-resize touch-none focus-visible:outline-none max-md:hidden',
        edge === 'end' ? '-right-1.5' : '-left-1.5',
        className,
      )}
    >
      <span
        aria-hidden="true"
        className="absolute inset-y-0 left-1/2 w-px -translate-x-1/2 transition-colors duration-150 ease-out
      group-hover/resize:w-0.5 group-hover/resize:bg-ring group-focus-visible/resize:w-0.5 group-focus-visible/resize:bg-ring"
      />
    </div>
  );
}
