import type { ReactNode } from 'react';
import type { WriteAction } from '../../app/writeAction';
import { Failure } from '../Primitives';
import {
  AlertDialog,
  AlertDialogCancel,
  AlertDialogContent,
  AlertDialogDescription,
  AlertDialogFooter,
  AlertDialogHeader,
  AlertDialogTitle,
} from '@/components/ui/alert-dialog';
import { useReturnFocus } from './dialogs';
import { WriteButton } from './WriteButton';

/** The failure of the last attempt and what it did not do ("The provider was not disabled"), for an action that can fail. */
type Outcome = { error?: unknown; errorTitle: string } | { error?: undefined; errorTitle?: undefined };

/**
 * Confirms a consequential action on the object its title names. While the action is pending its button shows progress and the dialog
 * cannot be dismissed; a failure keeps the dialog open with the reason. `children` holds a choice the action needs, and `ready` enables the
 * action once it is made. `write` is the action's write action when it changes data. Focus returns to the element that opened the dialog.
 */
export function ConfirmDialog({
  title,
  description,
  action,
  pendingAction,
  cancel = 'Cancel',
  destructive = false,
  pending = false,
  ready = true,
  error,
  errorTitle,
  write,
  onConfirm,
  onClose,
  children,
}: Outcome & {
  title: string;
  description: ReactNode;
  action: string;
  pendingAction?: string;
  cancel?: string;
  destructive?: boolean;
  pending?: boolean;
  ready?: boolean;
  write?: WriteAction;
  onConfirm: () => void;
  onClose: () => void;
  children?: ReactNode;
}) {
  useReturnFocus();
  return (
    <AlertDialog
      open
      onOpenChange={(open) => {
        if (!open && !pending) onClose();
      }}
    >
      <AlertDialogContent>
        <AlertDialogHeader>
          <AlertDialogTitle>{title}</AlertDialogTitle>
          <AlertDialogDescription asChild>
            <div className="grid gap-2">{description}</div>
          </AlertDialogDescription>
        </AlertDialogHeader>
        {children}
        {error != null && <Failure className="my-0" error={error} title={errorTitle} />}
        <AlertDialogFooter>
          <AlertDialogCancel disabled={pending}>{cancel}</AlertDialogCancel>
          <WriteButton
            action={write ?? { disabled: false }}
            variant={destructive ? 'destructive-solid' : 'default'}
            disabled={pending || !ready}
            onClick={onConfirm}
          >
            {pending ? (pendingAction ?? action) : action}
          </WriteButton>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>
  );
}
