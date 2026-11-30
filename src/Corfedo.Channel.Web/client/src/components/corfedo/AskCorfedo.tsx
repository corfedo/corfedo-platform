import { createContext, useCallback, useContext, useEffect, useMemo, useState, type ComponentProps, type ReactNode } from 'react';
import { useNavigate } from '@tanstack/react-router';
import { CorfedoMark } from './brand/CorfedoMark';
import { SelectionContextAction, type ContextReference } from './Context';
import { PreviewAction } from './PreviewPanel';
import { Button } from '@/components/ui/button';
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip';
import { cn } from '@/lib/utils';

type AskHandler = (references: ContextReference[]) => void;

const AskTarget = createContext<{ handler?: AskHandler; setHandler: (handler: AskHandler | undefined) => void } | undefined>(undefined);

/**
 * The shell's "Ask Corfedo": holds the handler of a page that takes references itself (useAskHandler) and offers "Ask Corfedo" over a
 * code or text selection anywhere in the page.
 */
export function AskScope({ children }: { children: ReactNode }) {
  const [handler, setState] = useState<AskHandler>();
  // A function state is set through an updater, so the handler is stored rather than called.
  const setHandler = useCallback((next: AskHandler | undefined) => setState(() => next), []);
  const value = useMemo(() => ({ handler, setHandler }), [handler, setHandler]);
  return (
    <AskTarget.Provider value={value}>
      {children}
      <SelectionAsk />
    </AskTarget.Provider>
  );
}

function SelectionAsk() {
  const ask = useAskCorfedo();
  return <SelectionContextAction onAsk={(reference) => ask([reference])} />;
}

/** Makes `handler` take the references of every "Ask Corfedo" while the calling page is shown, such as a thread adding them to its composer. */
export function useAskHandler(handler: AskHandler) {
  const setHandler = useContext(AskTarget)?.setHandler;
  useEffect(() => {
    if (!setHandler) return undefined;
    setHandler(handler);
    return () => setHandler(undefined);
  }, [handler, setHandler]);
}

/** Gives `references` to the page's handler (useAskHandler), or opens a new conversation with them attached as the user's sources and `question`. */
export function useAskCorfedo() {
  const navigate = useNavigate();
  const handler = useContext(AskTarget)?.handler;
  return useCallback(
    (references: ContextReference[], question?: string) =>
      handler && question === undefined ? handler(references) : void navigate({ to: '/', state: { ask: { references, question } } }),
    [handler, navigate],
  );
}

/**
 * The "Ask Corfedo" button of a page or toolbar about `reference`. `description` is its tooltip and says what is asked about;
 * `compact` hides the label below 640 px.
 */
export function AskCorfedo({
  reference,
  description,
  compact = false,
  variant = 'outline',
  className,
  ...button
}: { reference: ContextReference; description: string; compact?: boolean } & Omit<ComponentProps<typeof Button>, 'children' | 'onClick'>) {
  const ask = useAskCorfedo();
  return (
    <Tooltip>
      <TooltipTrigger asChild>
        <Button type="button" variant={variant} onClick={() => ask([reference])} className={className} {...button}>
          <CorfedoMark className="size-3.5 text-primary-accent" />
          <span className={cn(compact && 'max-sm:sr-only')}>Ask Corfedo</span>
        </Button>
      </TooltipTrigger>
      <TooltipContent>{description}</TooltipContent>
    </Tooltip>
  );
}

/** "Ask Corfedo" among a preview panel's header actions; `description` ("Ask about this file") is its tooltip and accessible name. */
export function AskCorfedoAction({ reference, description }: { reference: ContextReference; description: string }) {
  const ask = useAskCorfedo();
  return (
    <PreviewAction label={description} onClick={() => ask([reference])}>
      <CorfedoMark className="size-3.5 text-primary-accent" />
    </PreviewAction>
  );
}
