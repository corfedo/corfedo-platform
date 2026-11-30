import { Children, useEffect, useRef, useState, type FormEvent, type PropsWithChildren, type ReactNode } from 'react';
import { CheckIcon } from 'lucide-react';
import { offered, type WriteAction } from '../../app/writeAction';
import { Failure } from '../Primitives';
import { useReturnFocus } from './dialogs';
import { WriteButton, WriteReason } from './WriteButton';
import { Button } from '@/components/ui/button';
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/components/ui/dialog';
import { NativeSelect, NativeSelectOption } from '@/components/ui/native-select';
import { Switch } from '@/components/ui/switch';
import { cn } from '@/lib/utils';

/**
 * Independent single-value settings as one row list: each row names the
 * setting with its current value under the name and one action at the right, so rows reflow at any width.
 */
export function SettingRows({ children }: PropsWithChildren) {
  return <dl className="surface-group divide-y divide-hairline">{children}</dl>;
}

/**
 * One setting; `children` shows below the row (such as a save failure). `saved` shows "Saved" after the name while a change was just
 * saved, on the name's line so the value and the rows below stay in place, and `className` indents a setting that belongs to the row
 * above it.
 */
export function SettingRow({
  name,
  value,
  action,
  saved,
  className,
  children,
}: PropsWithChildren<{ name: string; value: ReactNode; action?: ReactNode; saved?: boolean; className?: string }>) {
  return (
    <div className={cn('grid grid-cols-[minmax(0,1fr)_auto] gap-x-4 px-4 py-3', className)}>
      <dt className="col-start-1 flex min-w-0 items-center gap-2 font-medium">
        <span className="min-w-0">{name}</span>
        {saved && <SavedStatus />}
      </dt>
      <dd className="col-start-1 mt-0.5 min-w-0 text-[0.8125rem] leading-5 text-muted-foreground">{value}</dd>
      {action && <dd className="col-start-2 row-span-2 row-start-1 flex items-center justify-end">{action}</dd>}
      {Children.toArray(children).length > 0 && <dd className="col-span-2 mt-3">{children}</dd>}
    </div>
  );
}

/** How long "Saved" stays after a save. */
const savedShownMs = 4000;

/**
 * "Saved" after a change was saved, announced politely. It shows for four seconds from the moment it is rendered and then leaves without
 * a transition. Render it while the last change is a saved one and stop rendering it when the next change starts, so every save shows it
 * for the full time.
 */
export function SavedStatus() {
  const [shown, setShown] = useState(true);
  useEffect(() => {
    const timer = window.setTimeout(() => setShown(false), savedShownMs);
    return () => window.clearTimeout(timer);
  }, []);
  if (!shown) return null;
  return (
    <span role="status" className="inline-flex items-center gap-1 font-normal whitespace-nowrap text-success">
      <CheckIcon className="size-4" aria-hidden="true" />
      Saved
    </span>
  );
}

/**
 * A settings change in a dialog: the title, an optional description, the fields, then the failure of the last save and the actions,
 * Cancel and the save action named for what it does. The fields scroll between the title and the actions; `wide` suits editors that hold
 * lists or tiles. While the save is pending the action shows `pendingAction` and the dialog cannot be dismissed; where writes are refused
 * with a reason the action is disabled with it. Focus returns to the element that opened the dialog.
 */
export function SettingDialog({
  title,
  description,
  wide,
  action,
  pendingAction = 'Saving…',
  write,
  ready = true,
  pending = false,
  error,
  errorTitle,
  summary,
  onSubmit,
  onClose,
  children,
}: PropsWithChildren<{
  title: string;
  description?: ReactNode;
  wide?: boolean;
  /** The save action's name ("Save", "Add to group"). */
  action: string;
  pendingAction?: string;
  write: WriteAction;
  /** Whether the entries can be saved; the save action is disabled until they can. */
  ready?: boolean;
  pending?: boolean;
  /** The failure of the last save; `errorTitle` says what was not done. */
  error?: unknown;
  errorTitle?: string;
  /** A line before the actions, such as what the change does. */
  summary?: ReactNode;
  onSubmit: () => void;
  onClose: () => void;
}>) {
  useReturnFocus();
  const submit = (event: FormEvent) => {
    event.preventDefault();
    if (ready && !pending) onSubmit();
  };
  return (
    <Dialog
      open
      onOpenChange={(open) => {
        if (!open && !pending) onClose();
      }}
    >
      <DialogContent
        className={cn('max-h-[calc(100dvh-4rem)] grid-rows-[auto_minmax(0,1fr)]', wide && 'sm:max-w-2xl')}
        {...(description ? {} : { 'aria-describedby': undefined })}
      >
        <DialogHeader>
          <DialogTitle>{title}</DialogTitle>
          {description && <DialogDescription>{description}</DialogDescription>}
        </DialogHeader>
        <form
          noValidate
          aria-label={title}
          aria-busy={pending}
          onSubmit={submit}
          className="grid min-h-0 grid-rows-[minmax(0,1fr)_auto] gap-4"
        >
          <div className="-mx-6 -my-1 grid content-start gap-4 overflow-y-auto px-6 py-1">{children}</div>
          <div className="grid gap-4">
            {error != null && <Failure className="my-0" error={error} title={errorTitle} />}
            <DialogFooter className={cn('items-center', wide && 'border-t pt-4')}>
              {summary}
              <Button type="button" variant="outline" disabled={pending} onClick={() => onClose()}>
                Cancel
              </Button>
              <WriteButton action={write} type="submit" disabled={pending || !ready}>
                {pending ? pendingAction : action}
              </WriteButton>
            </DialogFooter>
          </div>
        </form>
      </DialogContent>
    </Dialog>
  );
}

/** How a setting's dialog closes: `'saved'` after it saved a change, nothing when it was cancelled. */
export type SettingDialogClose = (outcome?: 'saved') => void;

/**
 * A setting changed in a dialog: Change (or the `action` named) opens the dialog `dialog` renders, which closes through the function it
 * gets. Focus then returns to Change, and a saved change shows "Saved" beside the setting's name for a few seconds. Change shows only
 * where the setting can be changed; the dialog's save action shows why it cannot be taken.
 */
export function DialogSetting({
  name,
  value,
  action = 'Change',
  label,
  writable,
  onOpen,
  dialog,
}: {
  name: string;
  value: ReactNode;
  action?: string;
  /** Change's accessible name when its text alone is ambiguous on the page. */
  label?: string;
  writable: boolean;
  /** Prepares the dialog's state when Change is chosen. */
  onOpen?: () => void;
  dialog: (close: SettingDialogClose) => ReactNode;
}) {
  const change = useSettingDialog();
  return (
    <>
      <SettingRow
        name={name}
        value={value}
        saved={change.saved}
        action={
          writable && (
            <Button
              ref={change.button}
              variant="outline"
              size="sm"
              aria-label={label}
              onClick={() => {
                onOpen?.();
                change.show();
              }}
            >
              {action}
            </Button>
          )
        }
      />
      {change.open && dialog(change.close)}
    </>
  );
}

/**
 * The state of a dialog that a Change button opens, for a setting row or a section's header: whether it is open, and whether the last one
 * saved a change. `button` goes on Change, which gets focus back when the dialog closes.
 */
export function useSettingDialog() {
  const [open, setOpen] = useState(false);
  const [saved, setSaved] = useState(false);
  const button = useRef<HTMLButtonElement>(null);
  const show = () => {
    setSaved(false);
    setOpen(true);
  };
  const close: SettingDialogClose = (outcome) => {
    setOpen(false);
    setSaved(outcome === 'saved');
    requestAnimationFrame(() => button.current?.focus());
  };
  return { open, saved, button, show, close };
}

/**
 * Change (or the `action` named) in a section's header, which opens the section's dialog; "Saved" shows beside it for a few seconds after
 * the dialog saved a change.
 */
export function SectionChange({
  change,
  action = 'Change',
  label,
}: {
  change: ReturnType<typeof useSettingDialog>;
  action?: string;
  label?: string;
}) {
  return (
    <span className="inline-flex items-center gap-3">
      {change.saved && <SavedStatus />}
      <Button ref={change.button} variant="outline" size="sm" aria-label={label} onClick={change.show}>
        {action}
      </Button>
    </span>
  );
}

/**
 * An on/off setting: the switch shows the saved state and asks to change it through `onRequest`, which saves the change (after a
 * confirmation where turning it off stops members' tools); it moves only once the change is saved.
 */
export function SwitchSetting({
  name,
  label = name,
  value,
  checked,
  onRequest,
  disabled,
  write,
  className,
  children,
}: PropsWithChildren<{
  name: string;
  /** The switch's accessible name when the visible name alone is ambiguous on the page. */
  label?: string;
  value: ReactNode;
  checked: boolean;
  onRequest?: (next: boolean) => void;
  disabled?: boolean;
  /** A change disabled with a reason shows the switch disabled with it, focusable through its wrapper. */
  write?: WriteAction;
  className?: string;
}>) {
  const control = (
    <Switch
      checked={checked}
      aria-label={label}
      disabled={disabled || !onRequest || write?.disabled}
      onCheckedChange={(next) => onRequest?.(next)}
    />
  );
  return (
    <SettingRow
      name={name}
      value={value}
      className={className}
      action={
        write?.reason === undefined ? (
          control
        ) : (
          <WriteReason reason={write.reason} name={label}>
            <span tabIndex={0} className="inline-flex rounded-full">
              {control}
            </span>
          </WriteReason>
        )
      }
    >
      {children}
    </SettingRow>
  );
}

/** The save a select setting starts, such as a mutation: the choice in flight while it is pending, and the failure of the last one. */
export type SettingSave<T extends string> = {
  mutate: (value: T, options: { onSuccess: () => void }) => void;
  reset: () => void;
  variables?: T;
  isPending: boolean;
  isError: boolean;
  error: unknown;
};

/**
 * A setting with a few named choices: a select that saves a choice when it is made. The select shows the choice while it saves and the
 * saved value otherwise, so a failed save returns to it; "Saved" shows beside the name for a few seconds and the failure shows in this
 * row. A change disabled with a reason shows the select disabled with it, focusable through its wrapper; readers who cannot change the
 * setting see the choice as text.
 */
export function SelectSetting<T extends string>({
  name,
  label = name,
  description,
  value,
  options,
  write,
  save,
  disabled,
  failure = 'The setting was not saved',
}: {
  name: string;
  /** The select's accessible name when the visible name alone is ambiguous on the page. */
  label?: string;
  /** What the setting controls; the select shows the choice. */
  description: ReactNode;
  value: T;
  options: readonly { value: T; label: string }[];
  write: WriteAction;
  save: SettingSave<T>;
  disabled?: boolean;
  /** What a failed save did not do; by default "The setting was not saved". */
  failure?: string;
}) {
  const [saved, setSaved] = useState(false);
  const shown = save.isPending && save.variables !== undefined ? save.variables : value;
  const control = (
    <NativeSelect
      aria-label={label}
      value={shown}
      disabled={disabled || save.isPending || write.disabled}
      onChange={(event) => {
        setSaved(false);
        save.reset();
        save.mutate(event.target.value as T, { onSuccess: () => setSaved(true) });
      }}
    >
      {options.map((option) => (
        <NativeSelectOption key={option.value} value={option.value}>
          {option.label}
        </NativeSelectOption>
      ))}
    </NativeSelect>
  );
  const action = !offered(write) ? (
    <span className="text-foreground">{options.find((option) => option.value === value)?.label}</span>
  ) : write.reason === undefined ? (
    control
  ) : (
    <WriteReason reason={write.reason} name={label}>
      <span tabIndex={0} className="inline-flex rounded-md">
        {control}
      </span>
    </WriteReason>
  );
  return (
    <SettingRow name={name} value={description} saved={saved} action={action}>
      {save.isError && <Failure className="my-0" error={save.error} title={failure} />}
    </SettingRow>
  );
}
