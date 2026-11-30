import type { ReactNode } from 'react';
import { CheckIcon, ChevronRightIcon } from 'lucide-react';
import { cn } from '@/lib/utils';

/**
 * One numbered setup instruction: an `h2` such as "1. Add Corfedo", an optional sentence and its content. Steps are
 * things the reader does, in order; a step carries no progress state, because the page cannot observe the reader's machine.
 * Where the reader is in a setup that spans several pages is `SetupPath`'s to say.
 */
export function SetupStep({
  number,
  title,
  description,
  children,
}: {
  number: number;
  title: string;
  description?: ReactNode;
  children?: ReactNode;
}) {
  return (
    <section className="grid gap-3">
      <div className="grid gap-1">
        <h2 className="text-base font-semibold">
          <span className="text-primary-accent tabular">{number}.</span> {title}
        </h2>
        {description && <p className="max-w-[75ch] text-muted-foreground">{description}</p>}
      </div>
      {children}
    </section>
  );
}

/**
 * A step the reader took on an earlier page of the setup, as one line in the steps' style: the numbered `h2`, a check and the value they
 * chose. It has no actions.
 */
export function DoneSetupStep({ number, title, value }: { number: number; title: string; value: ReactNode }) {
  return (
    <section className="flex flex-wrap items-center gap-x-2 gap-y-0.5">
      <h2 className="text-base font-semibold">
        <span className="sr-only">Done: </span>
        <span className="text-primary-accent tabular">{number}.</span> {title}
      </h2>
      <p className="flex min-w-0 items-center gap-1.5 text-muted-foreground">
        <CheckIcon className="size-4 shrink-0 text-success" aria-hidden="true" />
        <span className="min-w-0 break-words">{value}</span>
      </p>
    </section>
  );
}

/**
 * The phases of a setup that spans several pages, as one line directly under the page title: the phases before `current` are done, `current`
 * is the one this page belongs to, and the rest are still to come.
 */
export function SetupPath({ phases, current }: { phases: readonly string[]; current: number }) {
  return (
    <ol aria-label="Setup progress" className="-mt-4 mb-8 flex flex-wrap items-center gap-x-2 gap-y-1 text-sm text-muted-foreground">
      {phases.map((phase, index) => (
        <li
          key={phase}
          aria-current={index === current ? 'step' : undefined}
          className={cn('flex items-center gap-1.5', index === current && 'font-medium text-foreground')}
        >
          {index > 0 && <ChevronRightIcon className="size-4 text-muted-foreground" aria-hidden="true" />}
          {index < current && (
            <>
              <CheckIcon className="size-4 text-success" aria-hidden="true" />
              <span className="sr-only">Done: </span>
            </>
          )}
          {phase}
        </li>
      ))}
    </ol>
  );
}

/** What the reader needs before the first step of a setup: a short list under the heading "Before you start", after `intro` when the list needs one. */
export function BeforeYouStart({ intro, items }: { intro?: string; items: readonly string[] }) {
  return (
    <section className="grid gap-2">
      <h2 className="text-base font-semibold">Before you start</h2>
      {intro && <p className="max-w-[75ch] text-muted-foreground">{intro}</p>}
      <ul className="grid max-w-[75ch] list-disc gap-1 pl-5 text-muted-foreground">
        {items.map((item) => (
          <li key={item}>{item}</li>
        ))}
      </ul>
    </section>
  );
}
