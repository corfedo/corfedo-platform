import { useEffect, useId, useState, type KeyboardEvent, type ReactNode } from 'react';
import { keepPreviousData, useQueries, useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query';
import { AtSignIcon, BracesIcon, FileCodeIcon, FolderGit2Icon } from 'lucide-react';
import { browserReadFile } from '../../../api/generated';
import { responseData } from '../../../api/http';
import type { SecurityScope } from '../../../app/security';
import { useSecurityScope } from '../../../app/context';
import {
  directoryReference,
  fileReference,
  repositoryReference,
  symbolReference,
  type ContextReference,
} from '../../../components/corfedo/Context';
import { Loading } from '../../../components/Primitives';
import { fileCompletionsQuery, repositoryQuery, symbolCompletionsQuery, symbolLookupQuery } from '../../repositories/data/queries';
import { isCommitRef } from '../../repositories/model';
import { repositoriesQuery } from '../data/queries';
import type { ForgeLink } from './mentions';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Popover, PopoverContent, PopoverTrigger } from '@/components/ui/popover';
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip';
import { cn } from '@/lib/utils';

/** A repository the picker looks for files and symbols in. */
export type PickerRepository = { repositoryId: string; name: string };

/** One picker entry. Choosing it gives a reference, or the entries to choose from next (a symbol's definitions). */
export type MentionItem = {
  key: string;
  group: string;
  label: string;
  detail?: string;
  icon: ReactNode;
  choose: () => Promise<ContextReference | MentionItem[]>;
};

// Files and symbols are looked up in at most this many selected repositories, with this many entries each.
const searchedRepositories = 5,
  perRepository = 5;

/**
 * The picker's entries for `query`: readable repositories whose name
 * contains it, then files whose name or path starts with it and symbols whose name starts with it in `selected`, the repositories
 * already chosen as context or sources. Files and symbols come from each repository's published build. Nothing loads while `open` is false.
 */
export function useMentionItems(open: boolean, query: string, selected: PickerRepository[]) {
  const scope = useSecurityScope();
  const client = useQueryClient();
  const [q, setQ] = useState(query);
  useEffect(() => {
    const timer = window.setTimeout(() => setQ(query.trim()), 150);
    return () => window.clearTimeout(timer);
  }, [query]);
  const searched = open ? selected.slice(0, searchedRepositories) : [];
  const repositories = useQuery({ ...repositoriesQuery(scope, q), enabled: open, placeholderData: keepPreviousData });
  const published = useQueries({ queries: searched.map((item) => repositoryQuery(scope, item.repositoryId)) });
  const files = useQueries({
    queries: searched.map((item) => ({ ...fileCompletionsQuery(scope, item.repositoryId, q), enabled: q.length > 0 })),
  });
  const symbols = useQueries({
    queries: searched.map((item) => ({ ...symbolCompletionsQuery(scope, item.repositoryId, q), enabled: q.length > 1 })),
  });

  // Until the lookup for the typed text answers, the previous text's repositories show narrowed to the names that still match.
  const typed = query.trim().toLowerCase();
  const items: MentionItem[] = (open ? (repositories.data?.repositories ?? []) : [])
    .filter((item) => item.name.toLowerCase().includes(typed))
    .slice(0, 8)
    .map((item) => ({
      key: `repository:${item.repositoryId}`,
      group: 'Repositories',
      label: item.name,
      icon: <FolderGit2Icon />,
      choose: async () => repositoryReference(item.name, item.repositoryId),
    }));
  searched.forEach((repository, index) => {
    const commit = published[index].data?.publishedCommit;
    if (!commit) return;
    for (const path of (files[index].data?.paths ?? []).slice(0, perRepository))
      items.push({
        key: `file:${repository.repositoryId}:${path}`,
        group: 'Files',
        label: path,
        detail: repository.name,
        icon: <FileCodeIcon />,
        choose: async () => fileReference(repository.name, path, undefined, repository.repositoryId, commit),
      });
  });
  searched.forEach((repository, index) => {
    for (const name of (symbols[index].data?.suggestions ?? []).slice(0, perRepository))
      items.push({
        key: `symbol:${repository.repositoryId}:${name}`,
        group: 'Symbols',
        label: name,
        detail: repository.name,
        icon: <BracesIcon />,
        choose: () => definitions(client, scope, repository, name),
      });
  });
  const pending =
    repositories.isLoading ||
    typed !== q.toLowerCase() ||
    files.some((item) => item.isFetching && !item.data) ||
    symbols.some((item) => item.isFetching && !item.data);
  return { items, pending: pending && items.length === 0, failed: repositories.isError };
}

/** The definitions of a symbol name: one is the reference; several are entries to choose from. */
async function definitions(
  client: QueryClient,
  scope: SecurityScope,
  repository: PickerRepository,
  name: string,
): Promise<ContextReference | MentionItem[]> {
  const lookup = await client.fetchQuery(symbolLookupQuery(scope, repository.repositoryId, name));
  const found = lookup.matches.flatMap((match) =>
    match.status === 'Found' && match.symbol && match.path && match.revision
      ? [{ path: match.path, revision: match.revision, symbol: match.symbol }]
      : [],
  );
  const references = found.map((match) =>
    symbolReference(
      repository.name,
      name,
      match.path,
      [Number(match.symbol.lines.start), Number(match.symbol.lines.end)],
      Number(match.symbol.id),
      repository.repositoryId,
      match.revision,
    ),
  );
  if (references.length === 1) return references[0];
  return references.map((reference, index) => ({
    key: reference.source,
    group: `Definitions of ${name}`,
    label: `${found[index].path}:${found[index].symbol.lines.start}`,
    detail: found[index].symbol.kind,
    icon: <BracesIcon />,
    choose: async () => reference,
  }));
}

/**
 * Choosing in the picker: the highlighted entry, the entries shown after a choice that offers several (a symbol's definitions), and
 * the arrow keys, Enter or Tab and Escape for the element that holds focus. `onPick` receives the reference; `onClose` ends the picker.
 */
export function useMentionChoice(items: MentionItem[], onPick: (reference: ContextReference) => void, onClose: () => void, reset: unknown) {
  const [active, setActive] = useState(0);
  const [next, setNext] = useState<MentionItem[]>();
  const [choosing, setChoosing] = useState(false);
  const shown = next ?? items;
  useEffect(() => {
    setNext(undefined);
  }, [reset]);
  useEffect(() => setActive(0), [shown.length, reset]);
  const choose = async (item: MentionItem | undefined) => {
    if (!item || choosing) return;
    setChoosing(true);
    try {
      const chosen = await item.choose();
      if (Array.isArray(chosen)) {
        setNext(chosen);
        setActive(0);
      } else {
        setNext(undefined);
        onPick(chosen);
      }
    } catch {
      setNext([]);
    } finally {
      setChoosing(false);
    }
  };
  const keyDown = (event: KeyboardEvent) => {
    if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      event.preventDefault();
      setActive((index) => Math.max(0, Math.min(shown.length - 1, index + (event.key === 'ArrowDown' ? 1 : -1))));
    } else if (
      (event.key === 'Enter' || (event.key === 'Tab' && shown.length > 0)) &&
      !event.shiftKey &&
      !event.nativeEvent.isComposing &&
      event.keyCode !== 229
    ) {
      event.preventDefault();
      void choose(shown[active]);
    } else if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      onClose();
    } else return false;
    return true;
  };
  return { shown, active, setActive, choose, keyDown, choosing, nested: !!next };
}

/** The picker's list: entries grouped in order, the highlighted one marked for `aria-activedescendant` on the field that has focus. */
export function MentionList({
  id,
  choice,
  pending,
  failed,
}: {
  id: string;
  choice: ReturnType<typeof useMentionChoice>;
  pending: boolean;
  failed: boolean;
}) {
  const { shown, active, setActive, choose, nested } = choice;
  if (failed && !nested) return <p className="px-2 py-1.5 text-sm text-muted-foreground">Context could not be loaded.</p>;
  if (pending && !nested) return <Loading className="px-2">Loading context…</Loading>;
  if (shown.length === 0)
    return <p className="px-2 py-1.5 text-sm text-muted-foreground">{nested ? 'No definition was found.' : 'Nothing matches.'}</p>;
  return (
    <ul id={id} role="listbox" aria-label="Context" className="grid max-h-72 overflow-y-auto scrollbar-thin">
      {shown.map((item, index) => (
        <li key={item.key} role="presentation">
          {(index === 0 || shown[index - 1].group !== item.group) && (
            <p role="presentation" className="px-2 pt-1.5 pb-0.5 text-xs text-muted-foreground">
              {item.group}
            </p>
          )}
          <div
            id={`${id}-${index}`}
            role="option"
            aria-selected={index === active}
            onPointerMove={() => setActive(index)}
            onPointerDown={(event) => event.preventDefault()}
            onClick={() => void choose(item)}
            className={cn(
              'flex h-8 cursor-pointer items-center gap-2 rounded-md px-2 text-sm pointer-coarse:h-10 [&_svg]:size-4 [&_svg]:shrink-0 [&_svg]:text-muted-foreground',
              index === active && 'bg-accent',
            )}
          >
            {item.icon}
            <span className="min-w-0 truncate font-mono text-xs">{item.label}</span>
            {item.detail && <span className="ml-auto min-w-0 shrink truncate text-xs text-muted-foreground">{item.detail}</span>}
          </div>
        </li>
      ))}
    </ul>
  );
}

/** The "Add context" button: the picker with its own find field. */
export function AddContext({ selected, onPick }: { selected: PickerRepository[]; onPick: (reference: ContextReference) => void }) {
  const [open, setOpen] = useState(false);
  const [q, setQ] = useState('');
  const list = useId();
  const { items, pending, failed } = useMentionItems(open, q, selected);
  const close = () => {
    setOpen(false);
    setQ('');
  };
  const choice = useMentionChoice(
    items,
    (reference) => {
      onPick(reference);
      close();
    },
    close,
    q,
  );
  return (
    <Popover open={open} onOpenChange={(value) => (value ? setOpen(true) : close())}>
      <Tooltip>
        <TooltipTrigger asChild>
          <PopoverTrigger asChild>
            <Button type="button" variant="ghost" size="icon-sm" aria-label="Add context" className="text-muted-foreground">
              <AtSignIcon />
            </Button>
          </PopoverTrigger>
        </TooltipTrigger>
        <TooltipContent>Add context</TooltipContent>
      </Tooltip>
      <PopoverContent align="start" className="grid w-96 max-w-[calc(100vw-2rem)] gap-1 p-1">
        <Input
          value={q}
          onChange={(event) => setQ(event.target.value)}
          placeholder="Find repositories, files and symbols"
          aria-label="Find context"
          className="h-8"
          autoFocus
          aria-controls={list}
          aria-autocomplete="list"
          aria-activedescendant={choice.shown.length ? `${list}-${choice.active}` : undefined}
          onKeyDown={(event) => {
            choice.keyDown(event);
          }}
        />
        <MentionList id={list} choice={choice} pending={pending} failed={failed} />
      </PopoverContent>
    </Popover>
  );
}

/**
 * The reference a pasted forge link names, when it is a readable repository of the workspace (matched by canonical name) with a
 * published build. Paths are read at the link's commit when it names one, else at the published build; a path the link does not
 * mark as a file or a directory is a file when it reads as one.
 */
export async function linkReference(client: QueryClient, scope: SecurityScope, link: ForgeLink): Promise<ContextReference | undefined> {
  const canonical = `${link.host}/${link.name}`.toLowerCase();
  const page = await client.fetchQuery(repositoriesQuery(scope, canonical));
  const repository = page.repositories.find((item) => item.name.toLowerCase() === canonical);
  if (!repository) return undefined;
  if (link.kind === 'repository' || !link.path) return repositoryReference(repository.name, repository.repositoryId);
  const revision = isCommitRef(link.ref ?? '') ? link.ref!.toLowerCase() : repository.publishedCommit;
  if (!revision) return undefined;
  let kind = link.kind;
  if (kind === 'path') {
    const read = await scope
      .run((signal) =>
        responseData(
          browserReadFile({
            client: scope.client,
            signal,
            query: { repositoryId: repository.repositoryId, path: link.path!, revision, startLine: 1, endLine: 1 },
          }),
        ),
      )
      .catch(() => undefined);
    kind = read?.status === 'NotFound' ? 'directory' : 'file';
  }
  return kind === 'directory'
    ? directoryReference(repository.name, link.path, repository.repositoryId, revision)
    : fileReference(repository.name, link.path, link.lines, repository.repositoryId, revision);
}
