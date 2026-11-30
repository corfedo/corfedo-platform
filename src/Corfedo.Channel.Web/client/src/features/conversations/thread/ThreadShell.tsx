import type { ReactNode } from 'react';
import { ContextChip, type ContextReference } from '../../../components/corfedo/Context';
import { Button } from '@/components/ui/button';
import { cn } from '@/lib/utils';

/** The conversation and composer column: 48 rem of text, with the padding outside that bound. */
export const column = 'mx-auto w-full max-w-[calc(var(--container-3xl)+3rem)] px-6 max-sm:px-4';
/** The thread's frame, its scrolling column and the composer docked at its end, shared with the shell so the thread replaces it in place. */
export const threadFrame = 'flex h-full';
export const threadScroller =
  'relative flex min-w-0 flex-1 flex-col overflow-y-auto overscroll-y-none scrollbar-thin [scrollbar-gutter:stable]';
export const threadContent = cn(column, 'grid flex-1 content-start gap-6 pt-12 pb-6');
export const threadDock = cn(
  column,
  `sticky bottom-0 bg-background pt-2 pb-6
  before:pointer-events-none before:absolute before:inset-x-0 before:-top-6 before:h-6 before:bg-linear-to-t before:from-background`,
);

/**
 * A message the user sent from the landing, in the thread's layout before the thread loads: "Sending…" until the backend acknowledges
 * it, a send without an answer with Retry, or acknowledged, when the message turns solid and "Sending…" fades out.
 */
export function ThreadShell({
  text,
  references,
  state,
  onRetry,
  composer,
}: {
  text: string;
  references: ContextReference[];
  state: 'sending' | 'unknown' | 'sent';
  onRetry?: () => void;
  composer: ReactNode;
}) {
  return (
    <div data-page-fill className={threadFrame}>
      <div className={threadScroller}>
        <div className={threadContent}>
          <section aria-label="Message" className="grid content-start gap-6">
            <div className="ml-auto grid max-w-[85%] justify-items-end gap-1.5">
              {references.length > 0 && (
                <ul aria-label="Context" className="flex flex-wrap justify-end gap-1">
                  {references.map((reference) => (
                    <li key={reference.source} className="flex">
                      <ContextChip reference={reference} />
                    </li>
                  ))}
                </ul>
              )}
              <div
                className={cn(
                  'rounded-xl bg-muted px-4 py-2.5 text-base leading-7 wrap-break-word whitespace-pre-wrap',
                  state === 'sent' ? 'animate-sent-message' : 'opacity-70',
                )}
              >
                {text}
              </div>
              {state === 'unknown' ? (
                <p role="alert" className="flex items-center gap-2 text-sm text-muted-foreground">
                  Corfedo could not confirm that the message was sent.
                  <Button variant="link" size="sm" className="h-auto p-0" onClick={onRetry}>
                    Retry
                  </Button>
                </p>
              ) : (
                <p
                  role="status"
                  className={cn('h-5 overflow-hidden text-sm text-muted-foreground', state === 'sent' && 'animate-sent-note')}
                >
                  Sending…
                </p>
              )}
            </div>
          </section>
        </div>
        <div className={threadDock}>{composer}</div>
      </div>
    </div>
  );
}
