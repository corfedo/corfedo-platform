import type { ReactNode } from 'react';
import { RadioGroup, RadioGroupItem } from '@/components/ui/radio-group';
import { cn } from '@/lib/utils';

/** One option: its title, an optional muted line under the title, and optional content that applies only to this option, such as a picker. */
export type RadioOption<T extends string> = { value: T; title: ReactNode; line?: ReactNode; content?: ReactNode };

/**
 * One choice among a few options, as a radio group named by `label`. Each option is a radio with its title and line, which
 * choose it when clicked. Without a `value` no option is chosen, for a choice the reader makes without a default. The chosen
 * option's content shows directly under that option, indented to its text, so the fields of an option stay with it however many
 * options follow.
 */
export function RadioOptions<T extends string>({
  label,
  options,
  value,
  onValueChange,
  className,
}: {
  label: string;
  options: readonly RadioOption<T>[];
  value?: T;
  onValueChange: (value: T) => void;
  className?: string;
}) {
  return (
    <RadioGroup
      aria-label={label}
      value={value ?? null}
      onValueChange={(next) => onValueChange(next as T)}
      className={cn('gap-3', className)}
    >
      {options.map((option) => (
        <div key={option.value} className="grid gap-3">
          <label className="flex cursor-pointer items-start gap-2.5">
            <RadioGroupItem value={option.value} className="mt-0.5" />
            <span className="grid gap-0.5">
              <span className="font-medium">{option.title}</span>
              {option.line && <span className="text-muted-foreground">{option.line}</span>}
            </span>
          </label>
          {option.value === value && option.content && <div className="ml-6.5 grid gap-4">{option.content}</div>}
        </div>
      ))}
    </RadioGroup>
  );
}
