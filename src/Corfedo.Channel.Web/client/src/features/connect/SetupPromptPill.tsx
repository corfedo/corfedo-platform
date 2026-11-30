import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useSecurityScope } from '../../app/context';
import { BrandMark } from '../../components/corfedo/brand/BrandMark';
import { useCopy, type CopyState } from '../../components/corfedo/CodeSnippet';
import { admittedClients } from './channels';
import { installation } from './installation';
import { clientAccessQuery } from './queries';
import { setupPrompt } from './setupPrompt';
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip';
import { cn } from '@/lib/utils';

/** The setup prompt for the current workspace and its admitted clients; undefined while loading or when the workspace admits no MCP client. */
export function useSetupPrompt() {
  const scope = useSecurityScope();
  const access = useQuery(clientAccessQuery(scope)).data;
  const admitted = access ? admittedClients(access) : [];
  return admitted.length ? setupPrompt(installation, scope.tenant?.name ?? '', admitted) : undefined;
}

export const copiedMessage = 'Copied. Paste it into your coding agent.';

/** The polite announcement of a setup prompt copy. */
export function copyStatus(state: CopyState) {
  return state === 'copied' ? copiedMessage : state === 'failed' ? 'The setup prompt could not be copied.' : '';
}

/**
 * The landing pill: copies the setup prompt and announces it. It does not navigate or poll; the marks are decorative and the
 * label is the accessible name. Its tooltip describes the action after a hover delay and confirms the copy in place, so a
 * click keeps it open instead of dismissing it.
 */
export function SetupPromptPill({ prompt }: { prompt: string }) {
  const [state, copy] = useCopy(prompt);
  const [open, setOpen] = useState(false);
  return (
    <>
      <Tooltip open={open} onOpenChange={setOpen} delayDuration={600}>
        <TooltipTrigger asChild>
          <button
            type="button"
            onPointerDown={(event) => event.preventDefault()}
            onClick={(event) => {
              event.preventDefault();
              setOpen(true);
              void copy();
            }}
            className={cn(
              `inline-flex h-9 max-w-full min-w-0 items-center gap-2.5 rounded-full border bg-card pr-2 pl-4 text-sm font-medium
          text-foreground shadow-xs transition-colors duration-150 ease-out hover:bg-accent pointer-coarse:h-10`,
              state === 'copied' && 'border-success/50 bg-success/10 hover:bg-success/10',
            )}
          >
            <span className="truncate">Connect your agent to Corfedo</span>
            {/* Narrow screens leave the marks out. */}
            <span aria-hidden="true" className="flex shrink-0 items-center gap-1.5 max-sm:hidden">
              <BrandMark mark="claude-code" className="size-4" />
              <BrandMark mark="cursor" className="size-4" />
              <BrandMark mark="vscode" className="size-4" />
              <BrandMark mark="codex" className="size-4" />
            </span>
          </button>
        </TooltipTrigger>
        <TooltipContent>
          {state === 'copied'
            ? 'Setup prompt copied'
            : state === 'failed'
              ? 'The setup prompt could not be copied'
              : 'Copies a setup prompt for your AI coding agent'}
        </TooltipContent>
      </Tooltip>
      <span role="status" className="sr-only">
        {copyStatus(state)}
      </span>
    </>
  );
}
