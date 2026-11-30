import { Children, isValidElement, type ComponentProps, type MouseEvent, type ReactElement, type ReactNode } from 'react';
import { capture } from '../../app/analytics';
import type { WriteAction } from '../../app/writeAction';
import { Button } from '@/components/ui/button';
import { DropdownMenuItem } from '@/components/ui/dropdown-menu';
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip';

/**
 * The button of a final write action. An action disabled with a reason stays focusable and shows the reason on hover and focus; a
 * click takes no action and does not submit its form. Otherwise the button is disabled while the action is.
 */
export function WriteButton({ action, disabled, onClick, ...props }: ComponentProps<typeof Button> & { action: WriteAction }) {
  if (action.reason === undefined) return <Button {...props} disabled={disabled || action.disabled} onClick={onClick} />;
  return (
    <WriteReason reason={action.reason} name={props['aria-label'] ?? textOf(props.children)}>
      <Button {...props} aria-disabled="true" onClick={(event: MouseEvent) => event.preventDefault()} />
    </WriteReason>
  );
}

/**
 * A note a click on a disabled write action opens, registered by a build that has one. `anchor` places the note at the action's element,
 * which `trigger` renders.
 */
export type WriteNote = (props: {
  name?: string;
  anchor: (place: (element: ReactElement) => ReactElement) => ReactElement;
}) => ReactElement;

let note: WriteNote | undefined;
export function registerWriteNote(next: WriteNote) {
  note = next;
}

/**
 * Shows why a write control is disabled, on hover and focus; a click opens the registered note, if any.
 * `children` is one focusable element: a disabled control is wrapped in one so it can still show the reason. `name` names the action.
 */
export function WriteReason({ reason, name, children }: { reason: string; name?: string; children: ReactElement }) {
  const tooltip = (trigger: ReactElement) => (
    <Tooltip>
      <TooltipTrigger asChild>{trigger}</TooltipTrigger>
      <TooltipContent className="max-w-72">{reason}</TooltipContent>
    </Tooltip>
  );
  if (note) return note({ name, anchor: (place) => tooltip(place(children)) });
  return tooltip(children);
}

/**
 * The menu item of a write action taken on select. An action disabled with a reason shows the reason under its name, and selecting it
 * keeps the menu open and takes no action.
 */
export function WriteMenuItem({ action, onSelect, children, ...props }: ComponentProps<typeof DropdownMenuItem> & { action: WriteAction }) {
  if (action.reason === undefined)
    return (
      <DropdownMenuItem {...props} disabled={props.disabled || action.disabled} onSelect={onSelect}>
        {children}
      </DropdownMenuItem>
    );
  return (
    <DropdownMenuItem
      {...props}
      aria-disabled="true"
      className="flex-col items-start gap-0.5"
      onSelect={(event) => {
        event.preventDefault();
        capture('disabled_action_clicked', { action: textOf(children) });
      }}
    >
      <span>{children}</span>
      <span className="text-xs text-muted-foreground">{action.reason}</span>
    </DropdownMenuItem>
  );
}

/** The text of an action's label, which names the action. */
function textOf(node: ReactNode): string | undefined {
  const text = Children.toArray(node)
    .map((child) =>
      typeof child === 'string' || typeof child === 'number'
        ? String(child)
        : isValidElement<{ children?: ReactNode }>(child)
          ? (textOf(child.props.children) ?? '')
          : '',
    )
    .join('')
    .trim();
  return text || undefined;
}
