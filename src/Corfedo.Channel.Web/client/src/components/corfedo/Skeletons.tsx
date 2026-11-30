import { useRef } from 'react';
import { Skeleton } from '@/components/ui/skeleton';
import { cn } from '@/lib/utils';

/**
 * The shared skeleton pieces a first load shows in the shape of its content. They render inside
 * `Loading`, which hides them for the first 150 ms, keeps them from assistive technology and marks the section busy. Table rows are
 * `TableSkeleton` beside `DataTable`, which shares its cells.
 */

/** How long a first load shows nothing; the `appear-late` utility in app.css holds the same delay. */
export const loadingDelay = 150;

/**
 * The class that fades content in when it replaces a skeleton that was visible, that is when `pending` was true at the first render
 * and turned false after `shownAfter` (a loading state shown at once has 0); content that loads sooner, or was already loaded, shows
 * at once. Another `key` (another thread on the same page) starts over.
 */
export function useReveal(pending: boolean, key?: string, shownAfter = loadingDelay) {
  const state = useRef<{ key?: string; since?: number; reveal?: boolean }>(undefined);
  if (!state.current || state.current.key !== key) state.current = { key, since: pending ? performance.now() : undefined };
  const current = state.current;
  if (!pending && current.reveal === undefined)
    current.reveal = current.since !== undefined && performance.now() - current.since >= shownAfter;
  return current.reveal ? 'animate-reveal' : undefined;
}

// Line lengths that repeat with a period other than the number of lines a piece usually shows, so lines do not read as a pattern.
const lengths = [92, 76, 84, 58, 88, 70, 40];
const length = (index: number) => lengths[index % lengths.length];

/** Rows of a group, such as settings or a list of links: a name and a shorter value line in each row. */
export function RowListSkeleton({ rows = 4, className }: { rows?: number; className?: string }) {
  return (
    <div className={cn('surface-group divide-y divide-hairline', className)}>
      {Array.from({ length: rows }, (_, index) => (
        <div key={index} className="grid gap-2 px-4 py-3.5">
          <Skeleton className="h-3.5" style={{ width: `${length(index) / 3}%` }} />
          <Skeleton className="h-3" style={{ width: `${length(index + 3) / 2}%` }} />
        </div>
      ))}
    </div>
  );
}

/** A detail section: a strip of `tiles` (figures) and a list of `facts` (labels with their values), either or both. */
export function DetailSkeleton({ tiles = 0, facts = 0, className }: { tiles?: number; facts?: number; className?: string }) {
  return (
    <div className={cn('grid gap-6', className)}>
      {tiles > 0 && (
        <div className="grid grid-cols-4 gap-px overflow-hidden rounded-lg border border-group-border bg-hairline shadow-group max-lg:grid-cols-2">
          {Array.from({ length: tiles }, (_, index) => (
            <div key={index} className="grid gap-2.5 bg-group p-4">
              <Skeleton className="h-3 w-24" />
              <Skeleton className="h-6 w-16" />
              <Skeleton className="h-3 w-28" />
            </div>
          ))}
        </div>
      )}
      {facts > 0 && (
        <div className="grid gap-4">
          {Array.from({ length: facts }, (_, index) => (
            <div key={index} className="grid gap-1.5">
              <Skeleton className="h-2.5 w-20" />
              <Skeleton className="h-3.5" style={{ width: `${length(index + 1) * 0.7}%` }} />
            </div>
          ))}
        </div>
      )}
    </div>
  );
}

/** Lines of text or code; `code` indents some lines and keeps the code line height. */
export function LinesSkeleton({ lines = 12, code, className }: { lines?: number; code?: boolean; className?: string }) {
  return (
    <div className={cn('grid', code ? 'gap-3 font-mono' : 'gap-3.5', className)}>
      {Array.from({ length: lines }, (_, index) => (
        <Skeleton
          key={index}
          className={code ? 'h-2.5' : 'h-3'}
          style={{ width: `${length(index) * (code ? 0.6 : 1)}%`, marginLeft: code ? `${[0, 2, 4, 4, 2, 0, 2][index % 7]}ch` : undefined }}
        />
      ))}
    </div>
  );
}

/** A conversation: one question bubble at the end of the column and the lines of an answer. */
export function ConversationSkeleton() {
  return (
    <div className="grid content-start gap-6">
      <Skeleton className="ml-auto h-11 w-[55%] rounded-xl" />
      <LinesSkeleton lines={6} />
    </div>
  );
}
