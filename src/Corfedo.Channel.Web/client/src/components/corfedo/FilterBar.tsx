import { useId, useMemo, useRef, useState, type MouseEvent, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { ArrowUpDownIcon, FilterIcon, SearchIcon, XIcon } from 'lucide-react';
import { Button } from '@/components/ui/button';
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuLabel,
  DropdownMenuRadioGroup,
  DropdownMenuRadioItem,
  DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu';
import { cn } from '@/lib/utils';

export type FilterOption = { value: string; label: string };
/**
 * Values loaded for the typed text: `key` identifies the source in the query cache (the text is appended), and `load`
 * returns the matching values. Completion starts at the first typed character.
 */
export type FilterCompletion = { key: readonly unknown[]; load: (text: string, signal: AbortSignal) => Promise<FilterOption[]> };
/**
 * A filter the bar offers: its key as typed (`severity`), the values it accepts and whether it takes several. `options`
 * are always offered; `complete` adds values loaded for the typed text.
 */
export type FilterDefinition = {
  key: string;
  label: string;
  icon?: ReactNode;
  multiple?: boolean;
  options: FilterOption[];
  complete?: FilterCompletion;
};
/** An applied filter: one value of one filter. Several values of a filter match any of them. */
export type ActiveFilter = { key: string; value: string };

type Suggestion =
  | { kind: 'text'; text: string }
  | { kind: 'filter'; definition: FilterDefinition }
  | { kind: 'value'; definition: FilterDefinition; value: string; label: string };

/**
 * A search input that holds the applied filters as tokens, in the manner of GitHub's issue filter. Typing offers the
 * filters, then the values of the chosen one; `key:value` typed in full applies directly. Backspace in an empty input
 * removes the last token. With `onText` the bar also searches: typed text is offered first as "Search for …" and, once
 * applied, shows as a token like the filters; `minimumText` withholds the search until the trimmed text is that long.
 * Tokens are the only display of the applied filters and search, defaults included, so the page shows no separate filter
 * summary. A filter with a completion source offers the values it loads for the typed value text after its own options.
 */
export function FilterBar({
  label,
  definitions,
  filters,
  onFiltersChange,
  text,
  onText,
  minimumText = 1,
  placeholder = 'Filter',
}: {
  label: string;
  definitions: FilterDefinition[];
  filters: ActiveFilter[];
  onFiltersChange: (filters: ActiveFilter[]) => void;
  text?: string;
  onText?: (text: string | undefined) => void;
  minimumText?: number;
  placeholder?: string;
}) {
  const listbox = useId();
  const input = useRef<HTMLInputElement>(null);
  const [draft, setDraft] = useState('');
  const [pending, setPending] = useState<FilterDefinition>();
  const [open, setOpen] = useState(false);
  const [active, setActive] = useState(0);
  const definition = (key: string) => definitions.find((item) => item.key === key);

  // The filter whose values are being typed, either chosen from the list or typed as `key:`, and the value text.
  const typed = draft.trim().toLowerCase();
  const colon = typed.indexOf(':');
  const target = pending ?? (colon > 0 ? definitions.find((item) => item.key === typed.slice(0, colon)) : undefined);
  const term = target ? (pending ? typed : typed.slice(colon + 1)) : '';
  const completion = target?.complete;
  const completed = useQuery({
    queryKey: [...(completion?.key ?? []), term],
    queryFn: ({ signal }) => completion!.load(term, signal),
    enabled: completion !== undefined && term.length > 0,
    staleTime: 60_000,
    // While the next text loads, the previous values of the same source stay; another filter's values do not.
    placeholderData: (previous, query) =>
      query && JSON.stringify(query.queryKey.slice(0, -1)) === JSON.stringify(completion?.key) ? previous : undefined,
  });
  const loaded = completion && term ? completed.data : undefined;

  const suggestions = useMemo<Suggestion[]>(() => {
    if (target) {
      const options = [...new Map([...target.options, ...(loaded ?? [])].map((option) => [option.value, option])).values()];
      return options
        .filter((option) => !filters.some((item) => item.key === target.key && item.value === option.value))
        .filter((option) => !term || option.label.toLowerCase().includes(term) || option.value.toLowerCase().includes(term))
        .slice(0, 12)
        .map((option) => ({ kind: 'value', definition: target, value: option.value, label: option.label }));
    }
    const matching = definitions
      .filter((item) => item.multiple || !filters.some((filter) => filter.key === item.key))
      .filter((item) => !typed || item.key.startsWith(typed) || item.label.toLowerCase().includes(typed))
      .map((item) => ({ kind: 'filter' as const, definition: item }));
    // Text that names a filter offers the filter first; any other text offers the search first.
    return onText && typed.length >= minimumText
      ? matching.length
        ? [...matching, { kind: 'text', text: draft.trim() }]
        : [{ kind: 'text', text: draft.trim() }]
      : matching;
  }, [definitions, draft, filters, target, term, typed, loaded, onText, minimumText]);

  const apply = (next: ActiveFilter) => {
    const kept = definition(next.key)?.multiple ? filters : filters.filter((item) => item.key !== next.key);
    onFiltersChange([...kept, next]);
    setPending(undefined);
    setDraft('');
    setActive(0);
  };
  const choose = (suggestion: Suggestion) => {
    if (suggestion.kind === 'text') {
      onText?.(suggestion.text);
      setDraft('');
      setActive(0);
      setOpen(false);
    } else if (suggestion.kind === 'value') apply({ key: suggestion.definition.key, value: suggestion.value });
    else {
      setPending(suggestion.definition);
      setDraft('');
      setActive(0);
    }
    input.current?.focus();
  };
  const remove = (index: number) => onFiltersChange(filters.filter((_, position) => position !== index));
  /**
   * The remove and clear buttons disappear when used. A pointer press leaves focus where it was, and a button used from
   * the keyboard hands focus to the input, so focus stays in the bar and leaving it still closes the list.
   */
  const removal = (action: () => void) => ({
    onMouseDown: (event: MouseEvent) => event.preventDefault(),
    onClick: (event: MouseEvent<HTMLButtonElement>) => {
      event.stopPropagation();
      if (document.activeElement === event.currentTarget) input.current?.focus();
      action();
    },
  });
  const showList = open && suggestions.length > 0;
  const hasContent = filters.length > 0 || text || draft !== '' || pending;
  const token = (name: string, value: string, onRemove: () => void) => (
    <li key={`${name}:${value}`} className="inline-flex h-6 items-center overflow-hidden rounded-sm border text-xs">
      <span className="bg-muted px-1.5 leading-6 text-muted-foreground">{name}</span>
      <span className="bg-selected pl-1.5 leading-6 font-mono">{value}</span>
      <button
        type="button"
        {...removal(onRemove)}
        aria-label={`Remove ${name} ${value}`}
        className="grid size-6 place-items-center bg-selected hover:bg-accent"
      >
        <XIcon className="size-3.5" aria-hidden="true" />
      </button>
    </li>
  );

  return (
    <div
      className="relative min-w-0 flex-1"
      onBlur={(event) => {
        if (!event.currentTarget.contains(event.relatedTarget)) {
          setOpen(false);
          setPending(undefined);
        }
      }}
    >
      <div
        onClick={() => input.current?.focus()}
        className="flex min-h-8 cursor-text flex-wrap items-center gap-1 rounded-md border border-input bg-card py-0.5 pr-0.5 pl-2 has-[input:focus-visible]:outline-2 has-[input:focus-visible]:outline-offset-2 has-[input:focus-visible]:outline-ring pointer-coarse:min-h-10"
      >
        {onText ? (
          <SearchIcon className="mr-0.5 size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
        ) : (
          <FilterIcon className="mr-0.5 size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
        )}
        <ul aria-label="Applied filters" className="contents">
          {filters.map((filter, index) => {
            const item = definition(filter.key);
            return token(
              item?.label ?? filter.key,
              item?.options.find((option) => option.value === filter.value)?.label ?? filter.value,
              () => remove(index),
            );
          })}
          {text && token('Text', text, () => onText?.(undefined))}
        </ul>
        {pending && (
          <span className="inline-flex h-6 items-center rounded-sm border border-dashed px-1.5 text-xs text-muted-foreground">
            {pending.label}:
          </span>
        )}
        <input
          ref={input}
          role="combobox"
          aria-label={label}
          aria-expanded={showList}
          aria-controls={listbox}
          aria-autocomplete="list"
          aria-activedescendant={showList ? `${listbox}-${active}` : undefined}
          value={draft}
          placeholder={filters.length || text || pending ? '' : placeholder}
          onFocus={() => setOpen(true)}
          onChange={(event) => {
            setDraft(event.target.value);
            setActive(0);
            setOpen(true);
          }}
          onKeyDown={(event) => {
            if (event.nativeEvent.isComposing) return;
            if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
              event.preventDefault();
              setOpen(true);
              if (suggestions.length) setActive((active + (event.key === 'ArrowDown' ? 1 : suggestions.length - 1)) % suggestions.length);
            } else if (event.key === 'Enter') {
              event.preventDefault();
              if (showList) choose(suggestions[active]);
            } else if (event.key === 'Backspace' && draft === '') {
              if (pending) setPending(undefined);
              else if (text) onText?.(undefined);
              else if (filters.length) remove(filters.length - 1);
            } else if (event.key === 'Escape' && (open || pending)) {
              event.preventDefault();
              setOpen(false);
              setPending(undefined);
            }
          }}
          className="h-6 min-w-24 flex-1 bg-transparent text-sm outline-none placeholder:text-muted-foreground pointer-coarse:text-base"
        />
        {hasContent && (
          <Button
            type="button"
            variant="ghost"
            size="icon-sm"
            aria-label="Clear filters"
            className="size-6 text-muted-foreground pointer-coarse:size-8"
            {...removal(() => {
              onFiltersChange([]);
              setDraft('');
              setPending(undefined);
              onText?.(undefined);
            })}
          >
            <XIcon />
          </Button>
        )}
      </div>
      {showList && (
        <ul
          id={listbox}
          role="listbox"
          aria-label={pending ? `${pending.label} values` : 'Filters'}
          className="absolute top-full left-0 z-30 mt-1 max-h-80 w-72 overflow-y-auto rounded-lg border bg-popover p-1 shadow-lg"
        >
          {suggestions.map((suggestion, index) => (
            <li
              key={suggestion.kind === 'text' ? ' text' : suggestion.kind === 'value' ? suggestion.value : suggestion.definition.key}
              id={`${listbox}-${index}`}
              role="option"
              aria-selected={index === active}
              tabIndex={-1}
              onMouseDown={(event) => event.preventDefault()}
              onClick={() => choose(suggestion)}
              onMouseEnter={() => setActive(index)}
              className={cn(
                'flex h-8 cursor-pointer items-center gap-2 rounded-md px-2 text-sm pointer-coarse:h-10',
                index === active && 'bg-accent',
              )}
            >
              {suggestion.kind === 'text' ? (
                <>
                  <SearchIcon className="size-4 text-muted-foreground" aria-hidden="true" />
                  <span className="truncate">Search for “{suggestion.text}”</span>
                </>
              ) : suggestion.kind === 'filter' ? (
                <>
                  <span className="text-muted-foreground [&_svg]:size-4">{suggestion.definition.icon}</span>
                  <span className="flex-1">{suggestion.definition.label}</span>
                  <span className="font-mono text-xs text-muted-foreground">{suggestion.definition.key}:</span>
                </>
              ) : (
                <span className="truncate">{suggestion.label}</span>
              )}
            </li>
          ))}
        </ul>
      )}
    </div>
  );
}

/** The sort selector beside a filter bar: the current order as its label and the choices in a menu. */
export function SortMenu<T extends string>({
  value,
  options,
  onChange,
}: {
  value: T;
  options: { value: T; label: string }[];
  onChange: (value: T) => void;
}) {
  const current = options.find((option) => option.value === value) ?? options[0];
  return (
    <DropdownMenu>
      <DropdownMenuTrigger asChild>
        <Button variant="outline">
          <ArrowUpDownIcon />
          {current.label}
        </Button>
      </DropdownMenuTrigger>
      <DropdownMenuContent align="end" className="w-48">
        <DropdownMenuLabel className="text-xs text-muted-foreground">Sort by</DropdownMenuLabel>
        <DropdownMenuRadioGroup value={value} onValueChange={(next) => onChange(next as T)}>
          {options.map((option) => (
            <DropdownMenuRadioItem key={option.value} value={option.value}>
              {option.label}
            </DropdownMenuRadioItem>
          ))}
        </DropdownMenuRadioGroup>
      </DropdownMenuContent>
    </DropdownMenu>
  );
}
