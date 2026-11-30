import { useState } from 'react';
import { ChevronLeftIcon, ChevronRightIcon, ChevronsLeftIcon } from 'lucide-react';
import { Button } from '@/components/ui/button';

/**
 * Previous/Next over forward cursors: the page keeps the cursors it followed since the filters last changed. A page opened
 * from a link with a cursor offers First page instead of Previous.
 */
export function useCursorTrail(cursor: string | undefined, filters: unknown, go: (cursor: string | undefined) => void) {
  const key = JSON.stringify(filters);
  const [state, setState] = useState<{ key: string; trail: (string | undefined)[] }>({ key, trail: [] });
  const trail = state.key === key ? state.trail : [];
  return {
    next: (next: string) => {
      setState({ key, trail: [...trail, cursor] });
      go(next);
    },
    previous: trail.length
      ? () => {
          setState({ key, trail: trail.slice(0, -1) });
          go(trail[trail.length - 1]);
        }
      : undefined,
    first: !trail.length && cursor ? () => go(undefined) : undefined,
    /** Rows before this page, from the pages followed since the first; unknown on a page opened from a link with a cursor. */
    offset: (pageSize: number) => (!cursor ? 0 : trail.length ? trail.length * pageSize : undefined),
  };
}

/**
 * Previous/Next for a list on a page section whose filters live in the component, not in the URL: the cursor starts over when the
 * filters change.
 */
export function useSectionPages(filters: unknown) {
  const key = JSON.stringify(filters);
  const [state, setState] = useState<{ key: string; cursor?: string }>({ key });
  const cursor = state.key === key ? state.cursor : undefined;
  const trail = useCursorTrail(cursor, filters, (next) => setState({ key, cursor: next }));
  return { cursor, ...trail };
}

/** A list's matching rows: the total counted up to a cap, and where this page's rows sit when the trail knows it. */
export type PageCount = { offset?: number; rows: number; total: number; capped: boolean };

/** "41–60 of 1,234", "41–60 of more than 10,000", or "1,234 total" and "More than 10,000" when the page's position is unknown. */
export function countText({ offset, rows, total, capped }: PageCount) {
  const of = capped ? `more than ${total.toLocaleString('en-US')}` : total.toLocaleString('en-US');
  if (offset !== undefined && rows > 0)
    return `${(offset + 1).toLocaleString('en-US')}–${(offset + rows).toLocaleString('en-US')} of ${of}`;
  return capped ? `More than ${total.toLocaleString('en-US')}` : `${of} total`;
}

export function Pager({
  next,
  previous,
  first,
  count,
}: {
  next?: () => void;
  previous?: () => void;
  first?: () => void;
  count?: PageCount;
}) {
  const paged = !!(next || previous || first);
  if (!paged && !(count && count.total > 0)) return null;
  return (
    <div className="flex items-center justify-end gap-2">
      {count && count.total > 0 && <span className="mr-auto text-sm text-muted-foreground tabular">{countText(count)}</span>}
      {paged && (
        <>
          {first ? (
            <Button variant="outline" size="sm" onClick={first}>
              <ChevronsLeftIcon />
              First page
            </Button>
          ) : (
            <Button variant="outline" size="sm" disabled={!previous} onClick={previous}>
              <ChevronLeftIcon />
              Previous
            </Button>
          )}
          <Button variant="outline" size="sm" disabled={!next} onClick={next}>
            Next
            <ChevronRightIcon />
          </Button>
        </>
      )}
    </div>
  );
}
