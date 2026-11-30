import type { ReactNode } from 'react';
import { XIcon } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip';
import { cn } from '@/lib/utils';

/**
 * An optional, non-status prompt with a round close button beside it. On fine pointers the button shows while the hint is hovered
 * or anything in it has keyboard focus, and stays for half a second after the pointer leaves so an overshooting pointer can
 * still reach it. Its space is always reserved so revealing it never moves the hint; on coarse pointers it is always visible.
 * `dismissLabel` names what the button hides ("Dismiss setup prompt").
 */
export function DismissibleHint({
  dismissLabel,
  onDismiss,
  children,
  className,
}: {
  dismissLabel: string;
  onDismiss: () => void;
  children: ReactNode;
  className?: string;
}) {
  return (
    <div className={cn('group/hint inline-flex max-w-full items-center gap-2', className)}>
      {children}
      <Tooltip>
        <TooltipTrigger asChild>
          <Button
            type="button"
            variant="ghost"
            size="icon-sm"
            aria-label={dismissLabel}
            onClick={onDismiss}
            className="rounded-full text-muted-foreground transition-opacity duration-150 ease-out motion-reduce:transition-none
          pointer-fine:opacity-0 pointer-fine:delay-500 pointer-fine:group-hover/hint:opacity-100 pointer-fine:group-hover/hint:delay-0
          pointer-fine:group-has-focus-visible/hint:opacity-100 pointer-fine:group-has-focus-visible/hint:delay-0"
          >
            <XIcon />
          </Button>
        </TooltipTrigger>
        <TooltipContent>{dismissLabel}</TooltipContent>
      </Tooltip>
    </div>
  );
}
