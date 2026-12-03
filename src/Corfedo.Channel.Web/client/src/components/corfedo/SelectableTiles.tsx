import { useId, type ReactNode } from 'react';
import { RadioGroup } from 'radix-ui';
import { Checkbox } from '@/components/ui/checkbox';
import { cn } from '@/lib/utils';

/** One tile: a 16 px icon (usually a brand mark) shown before the title, which is the accessible name, and one muted line that describes it. */
export type Tile<T extends string> = { value: T; label: string; icon: ReactNode; line: ReactNode };

/**
 * A grid of bordered tiles used as one required choice, such as the Connect page's client. The tiles are a radio group: arrow keys
 * move the selection and the selected tile has the selected state and a primary border. Tiles wrap to fewer columns on narrow screens.
 */
export function SelectableTiles<T extends string>({
  label,
  options,
  value,
  onValueChange,
  className,
}: {
  label: string;
  options: readonly Tile<T>[];
  value: T;
  onValueChange: (value: T) => void;
  className?: string;
}) {
  const id = useId();
  return (
    <RadioGroup.Root
      aria-label={label}
      value={value}
      onValueChange={(next) => onValueChange(next as T)}
      className={cn('grid grid-cols-[repeat(auto-fill,minmax(10.5rem,1fr))] gap-2', className)}
    >
      {options.map((option) => (
        <RadioGroup.Item
          key={option.value}
          value={option.value}
          aria-labelledby={`${id}-${option.value}`}
          aria-describedby={`${id}-${option.value}-line`}
          className="grid min-h-16 grid-cols-[auto_minmax(0,1fr)] content-start items-center gap-x-2 gap-y-1 rounded-lg border bg-card p-3 text-left
        transition-colors duration-150 ease-out hover:bg-accent focus-visible:-outline-offset-2
        data-[state=checked]:border-primary-accent data-[state=checked]:bg-selected data-[state=checked]:hover:bg-selected"
        >
          <span aria-hidden="true" className="flex [&_svg]:size-4">
            {option.icon}
          </span>
          <span id={`${id}-${option.value}`} className="truncate font-medium">
            {option.label}
          </span>
          <span id={`${id}-${option.value}-line`} className="col-span-2 truncate text-sm text-muted-foreground">
            {option.line}
          </span>
        </RadioGroup.Item>
      ))}
    </RadioGroup.Root>
  );
}

const tileState = (checked: boolean, saved: boolean) =>
  checked ? (saved ? 'Allowed' : 'Will be added') : saved ? 'Will be removed' : 'Not allowed';

/**
 * Selectable tiles as a checkbox group, for choosing several products such as the allowed MCP clients. Each tile holds a real checkbox,
 * the 16 px mark and the name, and one line with its state against the saved selection; the legend counts the selected tiles.
 */
export function CheckboxTiles<T extends string>({
  label,
  options,
  value,
  saved,
  onValueChange,
  className,
}: {
  label: string;
  options: readonly Omit<Tile<T>, 'line'>[];
  value: readonly T[];
  saved: readonly T[];
  onValueChange: (value: T[]) => void;
  className?: string;
}) {
  const id = useId();
  return (
    <fieldset className={cn('grid gap-2', className)}>
      <legend className="mb-2 font-medium">
        {label}
        <span className="font-normal text-muted-foreground tabular">
          {' '}
          · {value.length} of {options.length} selected
        </span>
      </legend>
      <div className="grid grid-cols-[repeat(auto-fill,minmax(12rem,1fr))] gap-2">
        {options.map((option) => {
          const checked = value.includes(option.value),
            state = tileState(checked, saved.includes(option.value));
          return (
            <label
              key={option.value}
              className={cn(
                'grid min-h-14 cursor-pointer grid-cols-[auto_auto_minmax(0,1fr)] items-center gap-x-2.5 rounded-lg border bg-card px-3 py-2',
                'transition-colors duration-150 ease-out hover:bg-accent has-[:focus-visible]:outline-2 has-[:focus-visible]:-outline-offset-2 has-[:focus-visible]:outline-ring',
                checked && 'border-primary-accent bg-selected hover:bg-selected',
              )}
            >
              <Checkbox
                checked={checked}
                aria-describedby={`${id}-${option.value}`}
                className="focus-visible:outline-none"
                onCheckedChange={(next) =>
                  onValueChange(next === true ? [...value, option.value] : value.filter((item) => item !== option.value))
                }
              />
              <span aria-hidden="true" className="flex [&_svg]:size-4">
                {option.icon}
              </span>
              <span className="grid min-w-0">
                <span className="truncate font-medium">{option.label}</span>
                <span
                  id={`${id}-${option.value}`}
                  className={cn('truncate text-xs', state === 'Will be removed' ? 'text-warning' : 'text-muted-foreground')}
                >
                  {state}
                </span>
              </span>
            </label>
          );
        })}
      </div>
    </fieldset>
  );
}
