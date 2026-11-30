import { DetailSkeleton, LinesSkeleton } from '../../../components/corfedo/Skeletons';
import { Skeleton } from '@/components/ui/skeleton';
import { cn } from '@/lib/utils';

/** The Overview's columns: the README track is 80ch at the Markdown's base size, the reading width of rendered Markdown files. */
export const overviewGrid = 'grid items-start gap-x-12 gap-y-8 lg:grid-cols-[minmax(0,80ch)_17rem] lg:text-base';

/**
 * The repository header's line of facts while the repository loads, as the page title's description (inline, inside its paragraph). Like
 * the skeleton pieces it shows after 150 ms and is hidden from assistive technology.
 */
export function FactsLineSkeleton() {
  return (
    <span
      data-slot="skeleton"
      aria-hidden="true"
      className="appear-late inline-block h-3.5 w-80 max-w-full animate-pulse rounded-sm bg-muted align-middle motion-reduce:animate-none"
    />
  );
}

/** One header action while the repository loads (Open on its forge is nearly always offered), so the tabs keep their place where actions wrap. */
export function ActionSkeleton() {
  return (
    <div aria-hidden="true" className="appear-late">
      <Skeleton className="h-9 w-40 rounded-md" />
    </div>
  );
}

/** The route tabs while the repository loads. */
export function TabsSkeleton() {
  return (
    <div className="-mt-2 mb-6 flex h-9 items-center gap-5 border-b">
      {[16, 10, 22, 14].map((width) => (
        <Skeleton key={width} className="h-3" style={{ width: `${width / 4}rem` }} />
      ))}
    </div>
  );
}

/** The README while it loads: its file name above its lines. */
export function ReadmeSkeleton({ className }: { className?: string }) {
  return (
    <div className={cn('grid gap-4', className)}>
      <div className="flex h-8 items-center border-b pb-2">
        <Skeleton className="h-3.5 w-28" />
      </div>
      <LinesSkeleton lines={14} />
    </div>
  );
}

/** The Overview while the repository loads: the README beside the search field and the facts. */
export function OverviewSkeleton() {
  return (
    <div className={overviewGrid}>
      <ReadmeSkeleton className="max-w-[80ch]" />
      <div className="grid gap-6 max-lg:row-start-1">
        <Skeleton className="h-9 rounded-md" />
        <DetailSkeleton facts={4} />
      </div>
    </div>
  );
}
