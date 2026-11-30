import { Fragment, useEffect, useRef, useState, type ComponentProps, type ReactNode } from 'react';
import { CheckIcon, CopyIcon } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { SyntaxLine } from './Syntax';
import { useSyntaxTokens } from '@/lib/syntax/highlighter';
import { cn } from '@/lib/utils';

export type CopyState = 'idle' | 'copied' | 'failed';

/** Copies `text` (read at copy time when it is a function) to the clipboard; the state is "copied" or "failed" for two seconds. */
export function useCopy(text: string | (() => string)): [CopyState, () => Promise<void>] {
  const [state, setState] = useState<CopyState>('idle');
  const timer = useRef<number | undefined>(undefined);
  useEffect(() => () => window.clearTimeout(timer.current), []);
  const copy = async () => {
    window.clearTimeout(timer.current);
    try {
      await navigator.clipboard.writeText(typeof text === 'function' ? text() : text);
      setState('copied');
    } catch {
      setState('failed');
    }
    timer.current = window.setTimeout(() => setState('idle'), 2000);
  };
  return [state, copy];
}

/**
 * Copies `text` (read at click time when it is a function) to the clipboard; the label becomes "Copied" for two seconds
 * and the result is announced politely. `iconOnly` keeps the label for assistive technology only.
 */
export function CopyButton({
  text,
  label = 'Copy',
  iconOnly,
  icon,
  className,
  ...button
}: { text: string | (() => string); label?: string; iconOnly?: boolean; icon?: ReactNode } & Omit<
  ComponentProps<typeof Button>,
  'children'
>) {
  const [state, copy] = useCopy(text);
  return (
    <Button
      type="button"
      variant="ghost"
      size={iconOnly ? 'icon-sm' : 'sm'}
      {...button}
      onClick={(event) => {
        button.onClick?.(event);
        void copy();
      }}
      className={cn('text-muted-foreground', className)}
    >
      {state === 'copied' ? <CheckIcon className="text-success" aria-hidden="true" /> : (icon ?? <CopyIcon aria-hidden="true" />)}
      <span aria-live="polite" className={cn(iconOnly && 'sr-only')}>
        {state === 'copied' ? 'Copied' : state === 'failed' ? 'Copy failed' : label}
      </span>
    </Button>
  );
}

/**
 * A copy-ready snippet in the code frame: a header naming what the snippet is (file, shell, config) and the code
 * below, syntax-highlighted in `language` and scrolling horizontally inside the frame rather than the page. `wrap`
 * wraps long lines instead; `actions` are header controls before Copy. Copy copies `copyText` when the frame shows part of it.
 */
export function CodeSnippet({
  code,
  copyText = code,
  language,
  title,
  meta,
  wrap,
  actions,
  className,
}: {
  code: string;
  copyText?: string;
  language?: string;
  title: ReactNode;
  meta?: ReactNode;
  wrap?: boolean;
  actions?: ReactNode;
  className?: string;
}) {
  return (
    <figure className={cn('min-w-0 overflow-hidden rounded-lg border border-frame-border bg-card shadow-frame', className)}>
      <figcaption className="flex h-9 items-center gap-3 border-b bg-muted pr-1 pl-3">
        <span className="min-w-0 truncate font-mono text-code">{title}</span>
        {meta && <span className="truncate text-xs text-muted-foreground">{meta}</span>}
        <span className="ml-auto flex items-center">
          {actions}
          <CopyButton text={copyText} />
        </span>
      </figcaption>
      <SyntaxBlock code={code} language={language} wrap={wrap} />
    </figure>
  );
}

/**
 * Syntax-highlighted code without a frame, scrolling horizontally inside its container, or with long lines wrapped when `wrap` is set; it
 * is focusable so the keyboard can scroll it.
 */
export function SyntaxBlock({ code, language, wrap, className }: { code: string; language?: string; wrap?: boolean; className?: string }) {
  const tokens = useSyntaxTokens(code, language);
  return (
    <pre
      tabIndex={0}
      className={cn(
        'px-3 py-2.5 font-mono text-code focus-visible:-outline-offset-2',
        wrap ? 'break-words whitespace-pre-wrap' : 'overflow-x-auto',
        className,
      )}
    >
      <code>
        {tokens
          ? code.split('\n').map((line, index) => (
              <Fragment key={index}>
                {index > 0 && '\n'}
                <SyntaxLine text={line} tokens={tokens} line={index} />
              </Fragment>
            ))
          : code}
      </code>
    </pre>
  );
}
