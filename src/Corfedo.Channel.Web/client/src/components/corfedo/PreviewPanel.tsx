import { createContext, useContext, type ComponentProps, type ReactNode } from 'react';
import { ArrowLeftIcon, Maximize2Icon, Minimize2Icon, XIcon } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip';
import { cn } from '@/lib/utils';

/** An icon-only preview action with its name as tooltip and accessible label. */
export function PreviewAction({
  label,
  children,
  ...button
}: { label: string; children: ReactNode } & Omit<ComponentProps<typeof Button>, 'children'>) {
  return (
    <Tooltip>
      <TooltipTrigger asChild>
        <Button variant="ghost" size="icon-sm" aria-label={label} {...button} className={cn('text-muted-foreground', button.className)}>
          {children}
        </Button>
      </TooltipTrigger>
      <TooltipContent>{label}</TooltipContent>
    </Tooltip>
  );
}

/** The fullscreen state of the enclosing wide preview place; absent in the narrow sheet, which has no fullscreen. */
export const PreviewFullscreen = createContext<{ fullscreen: boolean; setFullscreen: (fullscreen: boolean) => void } | undefined>(
  undefined,
);

/**
 * The preview panel's frame: Back when there is in-panel history,
 * kind icon, title, provenance line, up to three actions, fullscreen and close, above content that scrolls on its own.
 * `toolbar` holds a view switch (Rendered/Raw) under the header; `notice` stays above the content while it scrolls. Escape leaves
 * fullscreen first, then closes.
 */
export function PreviewPanel({
  icon,
  title,
  provenance,
  actions,
  toolbar,
  notice,
  onBack,
  onClose,
  children,
}: {
  icon: ReactNode;
  title: ReactNode;
  provenance?: ReactNode;
  actions?: ReactNode;
  toolbar?: ReactNode;
  notice?: ReactNode;
  onBack?: () => void;
  onClose: () => void;
  children: ReactNode;
}) {
  const place = useContext(PreviewFullscreen);
  const fullscreen = place?.fullscreen;
  return (
    <div
      className="flex h-full flex-col"
      onKeyDown={(event) => {
        if (event.key !== 'Escape' || event.defaultPrevented) return;
        event.preventDefault();
        if (fullscreen) place?.setFullscreen(false);
        else onClose();
      }}
    >
      <header className="grid shrink-0 gap-0.5 border-b bg-muted py-2 pr-2 pl-2">
        <div className="flex min-w-0 items-center gap-1">
          {onBack && (
            <PreviewAction label="Back" onClick={onBack}>
              <ArrowLeftIcon />
            </PreviewAction>
          )}
          <h2 className={cn('flex min-w-0 flex-1 items-center gap-2 font-medium', !onBack && 'pl-2')}>
            <span aria-hidden="true" className="shrink-0 [&_svg]:size-4">
              {icon}
            </span>
            <span className="min-w-0 truncate">{title}</span>
          </h2>
          <div className="flex shrink-0 items-center gap-0.5">
            {actions}
            {place && (
              <PreviewAction label={fullscreen ? 'Exit fullscreen' : 'Fullscreen'} onClick={() => place.setFullscreen(!fullscreen)}>
                {fullscreen ? <Minimize2Icon /> : <Maximize2Icon />}
              </PreviewAction>
            )}
            <PreviewAction label="Close preview" onClick={onClose}>
              <XIcon />
            </PreviewAction>
          </div>
        </div>
        {provenance && <p className="min-w-0 truncate px-2 text-xs text-muted-foreground">{provenance}</p>}
      </header>
      {toolbar && <div className="flex shrink-0 items-center gap-2 border-b px-4 py-2">{toolbar}</div>}
      {notice && <div className="shrink-0 px-4 pt-3 pb-1">{notice}</div>}
      {/* Focusable so the keyboard can scroll content without controls of its own, such as source lines. */}
      <div
        tabIndex={0}
        data-preview-scroll
        className="relative min-h-0 flex-1 overflow-y-auto overscroll-y-none scrollbar-thin focus-visible:-outline-offset-2"
      >
        {children}
      </div>
    </div>
  );
}
