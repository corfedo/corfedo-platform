import { useEffect, useState } from 'react';
import { renderJobKey, renderPool, type RenderOutcome } from './client';
import type { RenderJob } from './protocol';

/**
 * The outcome of `job` on the shared render pool: undefined while it is queued or running, then its result or a failure. A new job, or
 * unmounting, cancels the previous one. Without a job the outcome stays undefined.
 */
export function useRenderJob<J extends RenderJob>(job: J | undefined): RenderOutcome<J> | undefined {
  const key = job ? renderJobKey(job) : '';
  const cached = job && renderPool.lookup(job);
  const [settled, setSettled] = useState<{ key: string; outcome: RenderOutcome<J> }>();
  useEffect(() => {
    if (!job || cached) return;
    const controller = new AbortController();
    renderPool.run(job, controller.signal).then(
      (outcome) => setSettled({ key, outcome }),
      () => {},
    );
    return () => controller.abort();
  }, [key]);
  return cached ?? (job && settled?.key === key ? settled.outcome : undefined);
}
