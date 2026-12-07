import { useDeferredValue, useEffect, useId, useRef, useState, type KeyboardEvent } from 'react';
import { keepPreviousData, useInfiniteQuery } from '@tanstack/react-query';
import { useVirtualizer } from '@tanstack/react-virtual';
import { AlertCircleIcon, CheckIcon, ChevronsUpDownIcon, PlusIcon, XIcon } from 'lucide-react';
import {
  browserDirectory,
  browserGroups,
  browserMembers,
  browserRepositoryCandidates,
  browserRepositoryChoices,
  type BrowserDirectoryKind,
  type BrowserDirectoryPage,
} from '../../api/generated';
import { responseData } from '../../api/http';
import { useSecurityScope } from '../../app/context';
import { Failure, Loading } from '../../components/Primitives';
import { SearchInput } from '../../components/corfedo/SearchInput';
import { chooseOne, select, selectionLimit, type Choice, type Mark } from './selectionState';
import { Button } from '@/components/ui/button';
import { Popover, PopoverContent, PopoverTrigger } from '@/components/ui/popover';
import { cn } from '@/lib/utils';

/*
 * Selection lists: a search field over the matches, which load page by page as the list
 * scrolls and render only the rows in view. A single choice is a combobox; several choices in a form are chips with the search in a
 * panel that opens under them; adding many entries on a page is the search beside the selection.
 */

export type { Choice, Mark } from './selectionState';

/** Where a list's rows come from: one page of matches for the trimmed search text, after an opaque cursor. */
export type ChoiceSource = {
  key: readonly unknown[];
  placeholder: string;
  empty: (q: string) => string;
  load: (q: string, cursor: string | undefined, signal: AbortSignal) => Promise<{ choices: Choice[]; nextCursor?: string | null }>;
};

const pageSize = 50;

export const kindLabels: Record<BrowserDirectoryKind, string> = { User: 'Member', ServiceAccount: 'Service account', Group: 'Group' };

/** Repositories the caller can see, by name. */
export function useRepositorySource(): ChoiceSource {
  const scope = useSecurityScope();
  return {
    key: [...scope.key, 'choices', 'repositories'],
    placeholder: 'Search repositories',
    empty: (q) => (q ? 'No repository matches.' : 'No repositories yet.'),
    load: async (q, cursor, signal) => {
      const page = await scope.run(
        (signal) =>
          responseData(browserRepositoryChoices({ client: scope.client, signal, query: { q: q || undefined, cursor, limit: pageSize } })),
        signal,
      );
      return {
        choices: page.repositories.map((x) => ({ id: x.repositoryId, name: x.name, detail: x.forgeHost })),
        nextCursor: page.nextCursor,
      };
    },
  };
}

/** The search field and empty text of a list of members, service accounts or groups, and its rows from one directory page. */
const people = { placeholder: 'Search by name', empty: (q: string) => (q ? 'Nobody matches.' : 'Nobody to add.') };
const directoryChoices = (page: BrowserDirectoryPage) => ({
  choices: page.entries.map((x) => ({ id: x.id, name: x.name ?? 'Unnamed account', detail: kindLabels[x.kind], kind: x.kind })),
  nextCursor: page.nextCursor,
});

/** Members, service accounts and groups of the workspace by name, for holders of DirectoryRead. */
export function useDirectorySource(kinds: BrowserDirectoryKind[]): ChoiceSource {
  const scope = useSecurityScope();
  return {
    key: [...scope.key, 'choices', 'directory', kinds],
    ...people,
    load: async (q, cursor, signal) =>
      directoryChoices(
        await scope.run(
          (signal) =>
            responseData(
              browserDirectory({ client: scope.client, signal, query: { q: q || undefined, kind: kinds, cursor, limit: pageSize } }),
            ),
          signal,
        ),
      ),
  };
}

/** The members and groups an administrator of the repository can give access to it, by name. */
export function useRepositoryCandidateSource(repositoryId: string): ChoiceSource {
  const scope = useSecurityScope();
  return {
    key: [...scope.key, 'choices', 'repository-candidates', repositoryId],
    ...people,
    load: async (q, cursor, signal) =>
      directoryChoices(
        await scope.run(
          (signal) =>
            responseData(
              browserRepositoryCandidates({
                client: scope.client,
                signal,
                path: { repositoryId },
                query: { q: q || undefined, cursor, limit: pageSize },
              }),
            ),
          signal,
        ),
      ),
  };
}

/** People and service accounts by name or email, for administrators who read members. */
export function useMemberSource(): ChoiceSource {
  const scope = useSecurityScope();
  return {
    key: [...scope.key, 'choices', 'members'],
    placeholder: 'Search by name or email',
    empty: (q) => (q ? 'Nobody matches.' : 'Nobody to add.'),
    load: async (q, cursor, signal) => {
      const page = await scope.run(
        (signal) => responseData(browserMembers({ client: scope.client, signal, query: { q: q || undefined, cursor, limit: pageSize } })),
        signal,
      );
      return {
        choices: page.members.map((x) => ({
          id: x.actorId,
          name: x.displayName || 'Unnamed account',
          kind: x.isServiceAccount ? ('ServiceAccount' as const) : ('User' as const),
          detail: x.isServiceAccount ? 'Service account' : (x.email ?? undefined),
          groups: x.groups.map((group) => group.groupId),
        })),
        nextCursor: page.nextCursor,
      };
    },
  };
}

/** The workspace's groups by name, with their description. */
export function useGroupSource(): ChoiceSource {
  const scope = useSecurityScope();
  return {
    key: [...scope.key, 'choices', 'groups'],
    placeholder: 'Search groups',
    empty: (q) => (q ? 'No group matches.' : 'This workspace has no groups.'),
    load: async (q, cursor, signal) => {
      const page = await scope.run(
        (signal) => responseData(browserGroups({ client: scope.client, signal, query: { q: q || undefined, cursor, limit: pageSize } })),
        signal,
      );
      return {
        choices: page.groups.map((x) => ({ id: x.groupId, name: x.name, detail: x.description ?? undefined, kind: 'Group' as const })),
        nextCursor: page.nextCursor,
      };
    },
  };
}

/** The search text and the loaded pages of matches for it. */
function useChoices(source: ChoiceSource) {
  const [text, setText] = useState('');
  const q = useDeferredValue(text.trim());
  const query = useInfiniteQuery({
    queryKey: [...source.key, q],
    initialPageParam: undefined as string | undefined,
    queryFn: ({ pageParam, signal }) => source.load(q, pageParam, signal),
    getNextPageParam: (page) => page.nextCursor ?? undefined,
    placeholderData: keepPreviousData,
  });
  return { text, setText, q, query, choices: query.data?.pages.flatMap((page) => page.choices) };
}

const rowHeight = 44;

/**
 * The search field and the matches below it as a listbox the field controls: arrow keys move through the rows, Enter picks one, and
 * the next page loads when the last loaded rows scroll into view. A row that `blocked` names cannot be picked.
 */
function ChoiceSearch({
  label,
  source,
  chosen,
  mark,
  blocked,
  multiple,
  onPick,
  panel,
}: {
  label: string;
  source: ChoiceSource;
  chosen: (choice: Choice) => boolean;
  mark?: (choice: Choice) => Mark | undefined;
  blocked?: (choice: Choice) => boolean;
  multiple?: boolean;
  onPick: (choice: Choice) => void;
  panel?: boolean;
}) {
  const id = useId();
  const list = useChoices(source);
  const { query, choices = [], q } = list;
  const [active, setActive] = useState(-1);
  const frame = useRef<HTMLDivElement>(null);
  const rows = useVirtualizer({ count: choices.length, getScrollElement: () => frame.current, estimateSize: () => rowHeight, overscan: 8 });
  const items = rows.getVirtualItems();
  const last = items.at(-1)?.index ?? -1;
  useEffect(() => {
    if (last >= choices.length - 5 && query.hasNextPage && !query.isFetchingNextPage && !query.isError) void query.fetchNextPage();
  }, [last, choices.length, query.hasNextPage, query.isFetchingNextPage, query.isError]);
  const disabled = (choice: Choice) => !!mark?.(choice)?.disabled || (!chosen(choice) && !!blocked?.(choice));
  const move = (index: number) => {
    if (choices.length === 0) return;
    const next = Math.max(0, Math.min(choices.length - 1, index));
    setActive(next);
    rows.scrollToIndex(next);
  };
  const keys = (event: KeyboardEvent<HTMLInputElement>) => {
    if (event.key === 'ArrowDown') {
      event.preventDefault();
      move(active + 1);
    } else if (event.key === 'ArrowUp') {
      event.preventDefault();
      move(active - 1);
    } else if (event.key === 'Enter') {
      event.preventDefault();
      const choice = choices[active];
      if (choice && !disabled(choice)) onPick(choice);
    }
  };
  const option = (index: number) => `${id}-option-${index}`;
  return (
    <div className={cn('grid gap-2', !panel && 'gap-0')}>
      <div className={cn(!panel && 'border-b p-2')}>
        <SearchInput
          type="search"
          role="combobox"
          aria-label={label}
          aria-expanded
          aria-controls={`${id}-list`}
          aria-autocomplete="list"
          aria-activedescendant={choices[active] ? option(active) : undefined}
          value={list.text}
          autoComplete="off"
          autoFocus={!panel}
          onValueChange={(text) => {
            list.setText(text);
            setActive(-1);
            rows.scrollToOffset(0);
          }}
          onKeyDown={keys}
          placeholder={source.placeholder}
        />
      </div>
      <div ref={frame} className={cn('overflow-y-auto', panel ? 'h-[28rem] rounded-md border' : 'max-h-72')}>
        {query.isError && choices.length === 0 ? (
          <Failure className="m-2" error={query.error} retry={() => void query.refetch()} />
        ) : !query.data ? (
          <Loading className="px-3">Searching…</Loading>
        ) : choices.length === 0 ? (
          <p className="px-3 py-2.5 text-muted-foreground">{source.empty(q)}</p>
        ) : (
          <div
            id={`${id}-list`}
            role="listbox"
            aria-label={label}
            aria-multiselectable={multiple || undefined}
            className="relative w-full"
            style={{ height: rows.getTotalSize() }}
          >
            {items.map((item) => {
              const choice = choices[item.index],
                selected = chosen(choice),
                marked = mark?.(choice),
                off = disabled(choice);
              return (
                <div
                  key={choice.id}
                  id={option(item.index)}
                  role="option"
                  aria-selected={selected}
                  aria-disabled={off || undefined}
                  data-index={item.index}
                  ref={rows.measureElement}
                  onMouseDown={(event) => event.preventDefault()}
                  onMouseMove={() => active !== item.index && setActive(item.index)}
                  onClick={() => {
                    setActive(item.index);
                    if (!off) onPick(choice);
                  }}
                  className={cn(
                    'absolute top-0 left-0 flex w-full cursor-pointer items-center gap-2.5 px-3 py-1.5',
                    item.index === active && 'bg-accent',
                    selected && 'bg-selected',
                    off && 'cursor-not-allowed text-muted-foreground',
                  )}
                  style={{ transform: `translateY(${item.start}px)`, minHeight: rowHeight }}
                >
                  {multiple && (
                    <span
                      aria-hidden="true"
                      className={cn(
                        'grid size-4 shrink-0 place-items-center rounded-[4px] border border-input',
                        selected && 'border-primary bg-primary text-primary-foreground',
                        off && 'opacity-50',
                      )}
                    >
                      {selected && <CheckIcon className="size-3.5" />}
                    </span>
                  )}
                  <Entry choice={choice} mark={marked} />
                  {!multiple && selected && <CheckIcon className="size-4 shrink-0 text-primary-accent" aria-hidden="true" />}
                </div>
              );
            })}
          </div>
        )}
        {query.isError && choices.length > 0 && <Failure className="m-2" error={query.error} retry={() => void query.fetchNextPage()} />}
        {query.isFetchingNextPage && <Loading className="px-3">Loading more…</Loading>}
      </div>
    </div>
  );
}

type ListProps = { label: string; source: ChoiceSource; mark?: (choice: Choice) => Mark | undefined };

/** A single choice as a combobox: the chosen entry on the button, the search in a popover. Choosing the chosen entry again clears it. */
export function SingleSelect({
  label,
  source,
  value,
  onChange,
  mark,
}: ListProps & { value?: Choice; onChange: (value: Choice | undefined) => void }) {
  const id = useId();
  const [open, setOpen] = useState(false);
  return (
    <div className="grid gap-1.5">
      <label htmlFor={id} className="font-medium">
        {label}
      </label>
      <Popover open={open} onOpenChange={setOpen}>
        <PopoverTrigger asChild>
          <Button
            id={id}
            type="button"
            variant="outline"
            aria-haspopup="listbox"
            className="h-auto min-h-9 w-full justify-between gap-2 py-1.5 font-normal"
          >
            {value ? (
              <span className="grid min-w-0 text-left">
                <span className="truncate">{value.name}</span>
                {value.detail && <span className="truncate text-xs text-muted-foreground">{value.detail}</span>}
              </span>
            ) : (
              <span className="text-muted-foreground">Choose {label.toLowerCase()}</span>
            )}
            <ChevronsUpDownIcon className="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
          </Button>
        </PopoverTrigger>
        <PopoverContent align="start" className="w-(--radix-popover-trigger-width) min-w-80 p-0">
          <ChoiceSearch
            label={`Search: ${label}`}
            source={source}
            mark={mark}
            chosen={(choice) => value?.id === choice.id}
            onPick={(choice) => {
              onChange(chooseOne(value, choice));
              setOpen(false);
            }}
          />
        </PopoverContent>
      </Popover>
    </div>
  );
}

const chipsShown = 12;

/**
 * Several choices in a form: the chosen entries as removable chips, and Add, which opens the search in a panel under it, in the flow of
 * the form. The panel stays open while entries are ticked, and Done or Escape closes it. The selection never holds more than `limit` entries.
 */
export function MultiSelect({
  label,
  source,
  value,
  onChange,
  mark,
  unavailable,
  limit = selectionLimit,
}: ListProps & { value: Choice[]; onChange: (value: Choice[]) => void; unavailable?: (choice: Choice) => boolean; limit?: number }) {
  const id = useId();
  const add = useRef<HTMLButtonElement>(null);
  const panel = useRef<HTMLDivElement>(null);
  const [open, setOpen] = useState(false);
  const [all, setAll] = useState(false);
  const close = () => {
    setOpen(false);
    add.current?.focus();
  };
  // Escape in the open panel closes the panel alone. The listener is on the window in the capture phase, so it runs before a dialog's own
  // Escape handling on the document.
  useEffect(() => {
    if (!open) return;
    panel.current?.scrollIntoView({ block: 'nearest' });
    const escape = (event: globalThis.KeyboardEvent) => {
      if (event.key !== 'Escape' || !panel.current?.contains(event.target as Node)) return;
      event.stopPropagation();
      setOpen(false);
      add.current?.focus();
    };
    window.addEventListener('keydown', escape, true);
    return () => window.removeEventListener('keydown', escape, true);
  }, [open]);
  const chosen = new Set(value.map((choice) => choice.id));
  const full = value.length >= limit;
  const shown = all ? value : value.slice(0, chipsShown);
  return (
    <fieldset className="grid gap-2">
      <legend className="mb-2 font-medium">{label}</legend>
      {value.length > 0 && (
        <ul aria-label={`Chosen ${label.toLowerCase()}`} className="flex flex-wrap items-center gap-1.5">
          {shown.map((choice) => {
            const off = !!unavailable?.(choice);
            return (
              <li
                key={choice.id}
                className={cn(
                  'inline-flex h-6 max-w-full items-center gap-0.5 rounded-md pr-0.5 pl-2 text-sm',
                  off ? 'bg-warning-container text-warning' : 'bg-group-strong',
                )}
              >
                {off && <AlertCircleIcon className="mr-0.5 size-3.5 shrink-0" aria-hidden="true" />}
                <span
                  className="truncate"
                  title={off ? `${choice.name} · Not available` : choice.detail ? `${choice.name} · ${choice.detail}` : choice.name}
                >
                  {choice.name}
                  {off && <span className="sr-only"> (not available)</span>}
                </span>
                <button
                  type="button"
                  aria-label={`Remove ${choice.name}`}
                  onClick={() => onChange(select(value, { type: 'remove', id: choice.id }, limit))}
                  className="grid size-5 shrink-0 place-items-center rounded text-muted-foreground hover:bg-accent hover:text-foreground"
                >
                  <XIcon className="size-3.5" aria-hidden="true" />
                </button>
              </li>
            );
          })}
          {value.length > chipsShown && (
            <li>
              <Button type="button" variant="link" size="sm" className="h-6 px-1" onClick={() => setAll((open) => !open)}>
                {all ? 'Show fewer' : `Show all ${value.length}`}
              </Button>
            </li>
          )}
        </ul>
      )}
      <div className="flex flex-wrap items-center gap-2">
        <Button
          ref={add}
          type="button"
          variant="outline"
          size="sm"
          aria-expanded={open}
          aria-controls={`${id}-search`}
          onClick={() => setOpen((open) => !open)}
        >
          <PlusIcon aria-hidden="true" />
          Add {label.toLowerCase()}
        </Button>
        {value.length > 1 && (
          <Button type="button" variant="ghost" size="sm" onClick={() => onChange(select(value, { type: 'clear' }, limit))}>
            Clear all
          </Button>
        )}
      </div>
      {open && (
        <div ref={panel} id={`${id}-search`} className="w-full max-w-96 overflow-hidden rounded-lg border bg-card">
          <ChoiceSearch
            label={`Search: ${label}`}
            source={source}
            mark={mark}
            multiple
            chosen={(choice) => chosen.has(choice.id)}
            blocked={() => full}
            onPick={(choice) => onChange(select(value, { type: 'toggle', choice }, limit))}
          />
          <div className="flex items-center justify-between gap-2 border-t px-3 py-2">
            <span className={cn('text-sm tabular', full ? 'text-warning' : 'text-muted-foreground')} aria-live="polite">
              {value.length} selected
            </span>
            <Button type="button" variant="ghost" size="sm" onClick={close}>
              Done
            </Button>
          </div>
        </div>
      )}
      {full && (
        <p role="status" className="text-warning">
          You can choose up to {limit} at a time.
        </p>
      )}
    </fieldset>
  );
}

/**
 * Adding many entries on a page: the search and its matches with a checkbox each, beside the selection with Remove each and Clear all.
 * On narrow screens the selection follows the matches. The selection never holds more than `limit` entries.
 */
export function BulkSelect({
  label,
  source,
  value,
  onChange,
  mark,
  limit = selectionLimit,
}: ListProps & { value: Choice[]; onChange: (value: Choice[]) => void; limit?: number }) {
  const chosen = new Set(value.map((choice) => choice.id));
  const full = value.length >= limit;
  return (
    <fieldset className="grid gap-2">
      <legend className="mb-2 font-medium">{label}</legend>
      <div className="grid gap-6 md:grid-cols-2">
        <ChoiceSearch
          panel
          label={`Search: ${label}`}
          source={source}
          mark={mark}
          multiple
          chosen={(choice) => chosen.has(choice.id)}
          blocked={() => full}
          onPick={(choice) => onChange(select(value, { type: 'toggle', choice }, limit))}
        />
        <section aria-label="Selected" className="grid content-start gap-2">
          <div className="flex h-9 items-center justify-between gap-2" aria-live="polite">
            <span className="font-medium tabular">{value.length} selected</span>
            {value.length > 0 && (
              <Button type="button" variant="ghost" size="sm" onClick={() => onChange(select(value, { type: 'clear' }, limit))}>
                Clear all
              </Button>
            )}
          </div>
          {value.length === 0 ? (
            <p className="rounded-md border border-dashed px-3 py-6 text-center text-muted-foreground">Choose entries from the list.</p>
          ) : (
            <ul className="max-h-[28rem] divide-y overflow-y-auto rounded-md border">
              {value.map((choice) => (
                <li key={choice.id} className="flex items-center gap-2 px-3 py-1.5">
                  <Entry choice={choice} />
                  <Button
                    type="button"
                    variant="ghost"
                    size="sm"
                    aria-label={`Remove ${choice.name}`}
                    onClick={() => onChange(select(value, { type: 'remove', id: choice.id }, limit))}
                  >
                    Remove
                  </Button>
                </li>
              ))}
            </ul>
          )}
          {full && (
            <p role="status" className="text-warning">
              You can choose up to {limit} at a time.
            </p>
          )}
        </section>
      </div>
    </fieldset>
  );
}

function Entry({ choice, mark }: { choice: Choice; mark?: Mark }) {
  return (
    <>
      <span className="grid min-w-0 flex-1">
        <span className="truncate">{choice.name}</span>
        {choice.detail && <span className="truncate text-xs text-muted-foreground">{choice.detail}</span>}
      </span>
      {mark && <span className="shrink-0 text-xs text-muted-foreground">{mark.label}</span>}
    </>
  );
}
