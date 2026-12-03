import type { ReactNode } from 'react';
import { ToggleGroup } from 'radix-ui';
import { cn } from '@/lib/utils';

/** One option; `icon` is shown before the label, which stays the accessible name. */
export type Segment<T extends string> = { value: T; label: string; icon?: ReactNode };

/**
 * One required selection that switches the view of the same subject (for example the MCP client). Arrow keys move
 * between options; the selected option cannot be cleared. Options wrap on narrow screens.
 */
export function SegmentedControl<T extends string>({
  label,
  options,
  value,
  onValueChange,
  className,
}: {
  label: string;
  options: readonly Segment<T>[];
  value: T;
  onValueChange: (value: T) => void;
  className?: string;
}) {
  return (
    <ToggleGroup.Root
      type="single"
      aria-label={label}
      value={value}
      onValueChange={(next) => {
        if (next) onValueChange(next as T);
      }}
      className={cn('inline-flex max-w-full flex-wrap gap-0.5 rounded-[10px] border bg-card p-0.5', className)}
    >
      {options.map((option) => (
        <ToggleGroup.Item
          key={option.value}
          value={option.value}
          className="inline-flex h-7 items-center gap-1.5 rounded-md px-2.5 text-sm text-muted-foreground transition-colors duration-150 ease-out
        hover:bg-accent hover:text-foreground focus-visible:-outline-offset-2 pointer-coarse:h-9
        data-[state=on]:bg-selected data-[state=on]:font-medium data-[state=on]:text-foreground data-[state=on]:ring-1 data-[state=on]:ring-input data-[state=on]:ring-inset"
        >
          {option.icon}
          {option.label}
        </ToggleGroup.Item>
      ))}
    </ToggleGroup.Root>
  );
}
