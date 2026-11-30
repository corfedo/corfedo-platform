import { cn } from '@/lib/utils';

/** Marks a thread whose latest answer is in progress. */
export function RunningDot({ className }: { className?: string }) {
  return (
    <span className={cn('inline-flex size-2 shrink-0 rounded-full bg-primary animate-pulse motion-reduce:animate-none', className)}>
      <span className="sr-only">Answer in progress</span>
    </span>
  );
}

/** Running threads are refreshed at this interval so their dots clear when the answers end. */
export const runningRefresh = 15_000;
