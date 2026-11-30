import type { PropsWithChildren, ReactNode } from 'react';
import { AlertCircleIcon } from 'lucide-react';
import { cn } from '@/lib/utils';

/**
 * A form section's entries as one row group, the look of setting rows for a form
 * that saves as a whole with Save at its end.
 */
export function FormRows({ children }: PropsWithChildren) {
  return <div className="surface-group divide-y divide-hairline">{children}</div>;
}

/**
 * One entry: its label and help, then its controls below them on the label's left edge, each as wide as its content needs. A switch is
 * `toggle` and sits at the right of the label instead. The control carries `id`, and its help is `${id}-hint`; `group` labels a group of
 * controls instead of one control. A `nested` row belongs to the switch row above it and is indented under it.
 */
export function FormRow({
  id,
  label,
  hint,
  toggle,
  error,
  group,
  nested,
  children,
}: PropsWithChildren<{
  id: string;
  label: string;
  hint?: ReactNode;
  toggle?: ReactNode;
  error?: string;
  group?: boolean;
  nested?: boolean;
}>) {
  const name = group ? (
    <span id={`${id}-label`} className="col-start-1 min-w-0 font-medium">
      {label}
    </span>
  ) : (
    <label htmlFor={id} className="col-start-1 min-w-0 font-medium">
      {label}
    </label>
  );
  return (
    <div
      role={group ? 'group' : undefined}
      aria-labelledby={group ? `${id}-label` : undefined}
      className={cn('grid grid-cols-[minmax(0,1fr)_auto] items-center gap-x-4 py-3 pr-4', nested ? 'pl-10' : 'pl-4')}
    >
      {name}
      {hint && (
        <p id={`${id}-hint`} className="col-start-1 mt-0.5 text-[0.8125rem] leading-5 text-muted-foreground">
          {hint}
        </p>
      )}
      {toggle && <div className="col-start-2 row-span-2 row-start-1 flex items-center justify-end">{toggle}</div>}
      {children && <div className="col-span-2 mt-1.5 grid gap-3">{children}</div>}
      {error && (
        <p role="alert" className="col-span-2 mt-1 flex items-center gap-1.5 text-danger">
          <AlertCircleIcon className="size-4" aria-hidden="true" />
          {error}
        </p>
      )}
    </div>
  );
}
