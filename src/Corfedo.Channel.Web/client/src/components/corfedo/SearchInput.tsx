import { useImperativeHandle, useRef, type ComponentProps, type Ref } from 'react';
import { SearchIcon, XIcon } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { cn } from '@/lib/utils';

/**
 * A text field with a leading search icon and a clear button while it holds text. Clearing returns focus to the field. The
 * browser's own clear control is hidden so there is only one.
 */
export function SearchInput({
  value,
  onValueChange,
  ref,
  className,
  ...props
}: Omit<ComponentProps<'input'>, 'value' | 'onChange' | 'ref'> & {
  value: string;
  onValueChange: (value: string) => void;
  ref?: Ref<HTMLInputElement>;
}) {
  const input = useRef<HTMLInputElement>(null);
  useImperativeHandle(ref, () => input.current!, []);
  return (
    <div className="relative">
      <SearchIcon
        className="pointer-events-none absolute top-1/2 left-2.5 size-4 -translate-y-1/2 text-muted-foreground"
        aria-hidden="true"
      />
      <Input
        ref={input}
        value={value}
        onChange={(event) => onValueChange(event.target.value)}
        className={cn('pl-8 [&::-webkit-search-cancel-button]:appearance-none', value && 'pr-8', className)}
        {...props}
      />
      {value && (
        <Button
          type="button"
          variant="ghost"
          size="icon-sm"
          aria-label="Clear"
          onClick={() => {
            onValueChange('');
            input.current?.focus();
          }}
          className="absolute top-1/2 right-1 size-6 -translate-y-1/2 text-muted-foreground pointer-coarse:size-8"
        >
          <XIcon />
        </Button>
      )}
    </div>
  );
}
