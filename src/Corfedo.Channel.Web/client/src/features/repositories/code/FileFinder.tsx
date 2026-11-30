import { useEffect, useId, useRef, useState } from 'react';
import { keepPreviousData, useQuery } from '@tanstack/react-query';
import { FileTypeIcon } from '@/lib/code-icons/CodeIcons';
import { useSecurityScope } from '../../../app/context';
import { Loading, Status } from '../../../components/Primitives';
import { SearchInput } from '../../../components/corfedo/SearchInput';
import { Popover, PopoverAnchor, PopoverContent } from '@/components/ui/popover';
import { cn } from '@/lib/utils';
import { fileCompletionsQuery } from '../data/queries';
import { nameOf } from './url';

/**
 * Go to file, above the tree: files in the repository's published build whose name starts with the typed text, or whose path
 * from the root does once the text contains a slash. Results open in a list below the field, so the tree stays in view; arrow keys
 * move through it and Enter opens the file. `focusRequest` focuses the field (the `t` and Ctrl/⌘ P shortcuts).
 */
export function FileFinder({
  repositoryId,
  pinned,
  onSelect,
  focusRequest,
  onFocusHandled,
}: {
  repositoryId: string;
  pinned: boolean;
  onSelect: (path: string) => void;
  focusRequest: boolean;
  onFocusHandled: () => void;
}) {
  const scope = useSecurityScope();
  const list = useId();
  const field = useRef<HTMLInputElement>(null);
  const anchor = useRef<HTMLDivElement>(null);
  const [text, setText] = useState('');
  const [prefix, setPrefix] = useState('');
  const [open, setOpen] = useState(false);
  const [active, setActive] = useState(0);
  useEffect(() => {
    const timer = window.setTimeout(() => setPrefix(text.trim().replace(/^\/+/, '')), 150);
    return () => window.clearTimeout(timer);
  }, [text]);
  useEffect(() => {
    if (focusRequest) {
      field.current?.focus();
      field.current?.select();
      onFocusHandled();
    }
  }, [focusRequest]);
  const completions = useQuery({
    ...fileCompletionsQuery(scope, repositoryId, prefix),
    enabled: prefix.length > 0,
    placeholderData: keepPreviousData,
  });
  const suggestions = prefix && completions.data ? completions.data.paths : [];
  useEffect(() => setActive(0), [suggestions.length, prefix]);
  const showing = open && !!prefix;
  const choose = (path: string) => {
    setOpen(false);
    setText('');
    field.current?.blur();
    onSelect(path);
  };

  return (
    <Popover open={showing} onOpenChange={setOpen}>
      <PopoverAnchor asChild>
        <div ref={anchor} className="px-px">
          <SearchInput
            ref={field}
            value={text}
            onValueChange={(value) => {
              setText(value);
              setOpen(true);
            }}
            onFocus={() => setOpen(true)}
            placeholder="Go to file"
            aria-label="Go to file"
            aria-keyshortcuts="t Control+P Meta+P"
            role="combobox"
            aria-autocomplete="list"
            aria-expanded={showing}
            aria-controls={list}
            aria-activedescendant={showing && suggestions.length ? `${list}-${active}` : undefined}
            onKeyDown={(event) => {
              if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
                event.preventDefault();
                setOpen(true);
                setActive((index) => Math.max(0, Math.min(suggestions.length - 1, index + (event.key === 'ArrowDown' ? 1 : -1))));
              } else if (event.key === 'Enter' && showing && suggestions[active]) {
                event.preventDefault();
                choose(suggestions[active]);
              }
            }}
          />
        </div>
      </PopoverAnchor>
      <PopoverContent
        align="start"
        onOpenAutoFocus={(event) => event.preventDefault()}
        onInteractOutside={(event) => {
          if (anchor.current?.contains(event.target as Node)) event.preventDefault();
        }}
        className="w-[min(40rem,calc(100vw-2rem))] p-1"
      >
        {completions.isError ? (
          <div className="p-2">
            <Status busy={false}>Files could not be loaded. Try again.</Status>
          </div>
        ) : completions.isPending ? (
          <Loading className="p-2">Finding files…</Loading>
        ) : suggestions.length === 0 ? (
          <p className="p-2 text-sm text-muted-foreground">No file name or path starts with “{prefix}”.</p>
        ) : (
          <ul id={list} role="listbox" aria-label="Files" className="max-h-80 overflow-y-auto scrollbar-thin">
            {suggestions.map((path, index) => (
              <li
                key={path}
                id={`${list}-${index}`}
                role="option"
                aria-selected={index === active}
                onPointerMove={() => setActive(index)}
                onPointerDown={(event) => event.preventDefault()}
                onClick={() => choose(path)}
                className={cn(
                  'flex h-8 cursor-pointer items-center gap-2 rounded-md px-2 font-mono text-code pointer-coarse:h-10',
                  index === active && 'bg-accent',
                )}
              >
                <FileTypeIcon path={path} />
                <span className="truncate">
                  <span className="text-muted-foreground">{path.slice(0, path.length - nameOf(path).length)}</span>
                  {nameOf(path)}
                </span>
              </li>
            ))}
          </ul>
        )}
        {pinned && <p className="border-t px-2 pt-1.5 pb-1 text-xs text-muted-foreground">Paths come from the indexed commit.</p>}
      </PopoverContent>
    </Popover>
  );
}
