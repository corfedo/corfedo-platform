import { Fragment, useMemo, useState } from 'react';
import { Link } from '@tanstack/react-router';
import {
  BlocksIcon,
  BoxIcon,
  ComponentIcon,
  EllipsisIcon,
  ListIcon,
  SquareFunctionIcon,
  TypeIcon,
  VariableIcon,
  type LucideIcon,
} from 'lucide-react';
import { CorfedoMark } from '../../../components/corfedo/brand/CorfedoMark';
import { CopyButton } from '../../../components/corfedo/CodeSnippet';
import { ForgeIcon } from '../../repositories/parts';
import { FileTypeIcon, LanguageIcon } from '@/lib/code-icons/CodeIcons';
import { SyntaxLine } from '../../../components/corfedo/Syntax';
import { useSyntaxTokens } from '@/lib/syntax/highlighter';
import { languageName } from '@/lib/languages';
import type { FileResult, RepositoryResult, SearchPage, SearchRepository, SourceChunk, SymbolResult } from '../model';
import type { Narrowing } from '../query/edit';
import { textLines, utf16Ranges } from '../ranges';
import { dependencyText } from '../repositories';
import type { PreviewTarget } from '../url';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Checkbox } from '@/components/ui/checkbox';
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu';
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip';
import { cn } from '@/lib/utils';
import { repositoryParam } from '../../repositories/address';

/** What result rows can do on the page: open the preview, narrow the scope, select files for Ask and ask about one. */
export type ResultActions = {
  open: (target: PreviewTarget) => void;
  isOpen: (target: PreviewTarget) => boolean;
  narrow: (narrowing: Narrowing) => void;
  askAboutFile: (result: FileResult) => void;
  selected: ReadonlySet<string>;
  toggleSelected: (key: string) => void;
  /** The name shown for a repository, and its forge provider when known. */
  repositoryName: (canonical: string) => string;
  provider: (canonical: string) => string | undefined;
  /** The page's repository table entry of a repository. */
  repository: (canonical: string) => SearchRepository | undefined;
};

export const fileKey = (result: { repositoryId: string; path: string }) => `${result.repositoryId}:${result.path}`;
const directoryOf = (path: string) => (path.includes('/') ? path.slice(0, path.lastIndexOf('/')) : '');
const visibleChunks = 3;

/** A chunk's lines and, by line number, its match ranges converted from byte offsets. */
export function chunkLines(chunk: SourceChunk) {
  return textLines(chunk.content, chunk.lines.start, utf16Ranges(chunk.content, chunk.highlights));
}

/** The lines of a chunk that hold matches, or its first line when it has none. */
export function matchLines(chunk: SourceChunk): [number, number] {
  const lines = [...chunkLines(chunk).matches.keys()];
  return lines.length ? [Math.min(...lines), Math.max(...lines)] : [chunk.lines.start, chunk.lines.start];
}

/** The chunks a file card shows: the engine orders chunks best first, the card shows the first three (or all once expanded) in
 * line order so each "⋮ N lines" separator counts forward. */
export function shownChunks(chunks: SourceChunk[], expanded: boolean): SourceChunk[] {
  return (expanded ? chunks : chunks.slice(0, visibleChunks)).toSorted((a, b) => a.lines.start - b.lines.start);
}

/** The file name opens the file at its best match, the engine's first chunk. */
export function fileTarget(result: FileResult): PreviewTarget {
  const best = result.contentMatch?.chunks[0];
  return { kind: 'source', repositoryId: result.repositoryId, path: result.path, lines: best && matchLines(best) };
}

/** The page's results by type: file groups with chunks, symbol declarations or repositories. */
export function Results({ page, actions }: { page: SearchPage; actions: ResultActions }) {
  if (page.resultType === 'Symbol')
    return (
      <ul className="surface-group divide-y divide-hairline overflow-hidden">
        {page.results.map(
          (result, index) =>
            result.kind === 'Symbol' && (
              <li key={`${fileKey(result)}:${result.symbol?.lines.start ?? index}:${result.symbol?.name ?? ''}`}>
                <SymbolRow result={result} actions={actions} />
              </li>
            ),
        )}
      </ul>
    );
  if (page.resultType === 'Repository')
    return (
      <ul className="surface-group divide-y divide-hairline overflow-hidden">
        {page.results.map(
          (result) =>
            result.kind === 'Repository' && (
              <li key={result.repositoryId}>
                <RepositoryRow result={result} actions={actions} />
              </li>
            ),
        )}
      </ul>
    );
  return (
    <div className="grid gap-3">
      {page.results.map((result) => result.kind === 'File' && <FileGroup key={fileKey(result)} result={result} actions={actions} />)}
    </div>
  );
}

function FileGroup({ result, actions }: { result: FileResult; actions: ResultActions }) {
  const [expanded, setExpanded] = useState(false);
  const key = fileKey(result);
  const selected = actions.selected.has(key);
  const selecting = actions.selected.size > 0;
  const language = result.language;
  const chunks = result.contentMatch?.chunks ?? [];
  const shown = shownChunks(chunks, expanded);
  const hiddenMatches = chunks.slice(shown.length).reduce((total, chunk) => total + chunk.highlights.length, 0);
  const matchCount = result.contentMatch?.ranges.length ?? 0;
  const body = chunks.length > 0;
  const name = result.path.slice(result.path.lastIndexOf('/') + 1);
  const openFile = () => actions.open(fileTarget(result));
  const reveal = 'pointer-fine:not-group-hover/file:not-group-focus-within/file:opacity-0';
  return (
    <article
      aria-label={`${result.repository} ${result.path}`}
      data-selected={selected || undefined}
      className={cn(
        'group/file @container min-w-0 overflow-hidden rounded-lg border border-frame-border bg-card',
        selected && 'border-primary-accent/50',
      )}
    >
      <header className={cn('flex h-8 min-w-0 items-center gap-1.5 bg-muted pr-1 pl-2 pointer-coarse:h-10', body && 'border-b')}>
        <span
          className={cn(
            'grid size-5 shrink-0 place-items-center',
            !selecting && 'md:pointer-fine:not-group-hover/file:not-group-focus-within/file:opacity-0',
          )}
        >
          <Checkbox checked={selected} onCheckedChange={() => actions.toggleSelected(key)} aria-label={`Select ${name} for Ask`} />
        </span>
        <button
          type="button"
          data-preview-keep
          onClick={openFile}
          title={`${result.repository} / ${result.path}`}
          className="mr-auto flex min-w-0 items-center rounded-sm px-0.5 text-left font-mono text-code hover:underline focus-visible:outline-offset-0"
        >
          {/* Path typography: the repository truncates first, then the directory, and the file name stays whole. A
            narrow header leaves out the directory, keeps a few characters of the repository and then truncates the
            file name. */}
          <span className="min-w-0 shrink-[2] truncate text-muted-foreground @max-md:min-w-[5ch]">
            {actions.repositoryName(result.repository)}
          </span>
          <span className="shrink-0 px-1 text-muted-foreground">/</span>
          <span className="min-w-0 truncate text-muted-foreground @max-md:hidden">
            {result.path.slice(0, result.path.lastIndexOf('/') + 1)}
          </span>
          <FileTypeIcon path={result.path} language={language} className="mx-1" />
          <span className="shrink-0 truncate font-semibold @max-md:min-w-0 @max-md:shrink-[0.01]">{name}</span>
        </button>
        {/* Narrow headers leave out the language, then the match count, so neither overlaps the file name. */}
        <span className="flex shrink-0 items-center gap-2 pl-2 text-xs text-muted-foreground @max-md:hidden">
          {language && <span className="@max-lg:hidden">{languageName(language)}</span>}
          {matchCount > 0 && (
            <span className="tabular">
              {matchCount}
              {result.contentMatch!.rangesTruncated && '+'}{' '}
              {matchCount === 1 && !result.contentMatch!.rangesTruncated ? 'match' : 'matches'}
            </span>
          )}
        </span>
        <span className={cn('flex shrink-0 items-center', reveal)}>
          <Tooltip>
            <TooltipTrigger asChild>
              <CopyButton iconOnly label="Copy path" text={result.path} />
            </TooltipTrigger>
            <TooltipContent>Copy path</TooltipContent>
          </Tooltip>
          <DropdownMenu>
            <DropdownMenuTrigger asChild>
              <Button variant="ghost" size="icon-sm" className="text-muted-foreground" aria-label={`Actions for ${name}`}>
                <EllipsisIcon />
              </Button>
            </DropdownMenuTrigger>
            <DropdownMenuContent align="end">
              {directoryOf(result.path) && (
                <DropdownMenuItem
                  onSelect={() => actions.narrow({ kind: 'directory', repository: result.repository, path: directoryOf(result.path) })}
                >
                  Search in this directory
                </DropdownMenuItem>
              )}
              <DropdownMenuItem onSelect={() => actions.narrow({ kind: 'repository', repository: result.repository })}>
                Search in this repository
              </DropdownMenuItem>
              <DropdownMenuItem onSelect={() => actions.narrow({ kind: 'exclude', repository: result.repository })}>
                Exclude this repository
              </DropdownMenuItem>
              <DropdownMenuSeparator />
              <DropdownMenuItem asChild>
                <Link
                  to="/repositories/$repository"
                  params={{ repository: repositoryParam({ repositoryId: result.repositoryId, name: result.repository }) }}
                >
                  Open repository
                </Link>
              </DropdownMenuItem>
              <DropdownMenuItem onSelect={() => actions.askAboutFile(result)}>
                <CorfedoMark className="text-primary-accent" />
                Ask Corfedo about this file
              </DropdownMenuItem>
            </DropdownMenuContent>
          </DropdownMenu>
        </span>
      </header>
      {body && (
        <div className="overflow-x-auto scrollbar-thin">
          {shown.map((chunk, index) => {
            const previous = shown[index - 1];
            const gap = previous ? chunk.lines.start - previous.lines.end - 1 : 0;
            const target: PreviewTarget = {
              kind: 'source',
              repositoryId: result.repositoryId,
              path: result.path,
              lines: matchLines(chunk),
            };
            return (
              <div key={`${chunk.bytes.start}`} className="min-w-max">
                {gap > 0 && (
                  <p aria-hidden="true" className="sticky left-0 flex h-5 w-max items-center font-mono text-xs text-muted-foreground">
                    <span className="w-12 pr-4 text-right">⋮</span>
                    {gap} {gap === 1 ? 'line' : 'lines'}
                  </p>
                )}
                <ChunkButton
                  chunk={chunk}
                  name={name}
                  language={language}
                  active={actions.isOpen(target)}
                  onOpen={() => actions.open(target)}
                />
              </div>
            );
          })}
          {hiddenMatches > 0 && (
            <Button variant="ghost" size="sm" className="sticky left-10 my-1 ml-10 text-muted-foreground" onClick={() => setExpanded(true)}>
              Show {hiddenMatches} more {hiddenMatches === 1 ? 'match' : 'matches'} in this file
            </Button>
          )}
        </div>
      )}
    </article>
  );
}

/** A chunk as one control: Enter or a click opens it in the preview; `j` and `k` move between chunks. */
function ChunkButton({
  chunk,
  name,
  language,
  active,
  onOpen,
}: {
  chunk: SourceChunk;
  name: string;
  language?: string;
  active: boolean;
  onOpen: () => void;
}) {
  const { lines, matches } = useMemo(() => chunkLines(chunk), [chunk]);
  const tokens = useSyntaxTokens(lines.join('\n'), language);
  const first = matches.size ? Math.min(...matches.keys()) : chunk.lines.start;
  return (
    <button
      type="button"
      data-search-match=""
      data-preview-keep
      aria-pressed={active}
      onClick={onOpen}
      aria-label={`Open lines ${chunk.lines.start}–${chunk.lines.end} of ${name}`}
      title={`Line ${first}`}
      className={cn(
        'group/chunk relative block w-full min-w-max text-left font-mono text-code transition-colors duration-150 ease-out hover:bg-accent',
        // The focus ring is drawn above the sticky gutter, which would otherwise cover the button's own outline.
        'focus-visible:outline-none focus-visible:after:pointer-events-none focus-visible:after:absolute focus-visible:after:inset-0 focus-visible:after:z-10 focus-visible:after:outline-2 focus-visible:after:-outline-offset-2 focus-visible:after:outline-ring',
        active && 'bg-selected hover:bg-selected',
      )}
    >
      {lines.map((line, index) => {
        const edges = cn(index === 0 && 'pt-1', index === lines.length - 1 && 'pb-1');
        return (
          <span key={index} className="flex">
            {/* The gutter stays in view while long lines scroll; the row tints are translucent, so they are
                layered over the card colour to hide the code passing underneath. */}
            <span
              className={cn(
                'sticky left-0 w-12 shrink-0 bg-card pr-4 text-right text-muted-foreground tabular select-none',
                active
                  ? 'bg-[image:linear-gradient(var(--selected),var(--selected))] shadow-[inset_2px_0_0_var(--primary-accent)]'
                  : 'group-hover/chunk:bg-[image:linear-gradient(var(--accent),var(--accent))]',
                edges,
              )}
            >
              {chunk.lines.start + index}
            </span>
            <span className={cn('pr-4 whitespace-pre', edges)}>
              <SyntaxLine text={line} tokens={tokens} line={index} matches={matches.get(chunk.lines.start + index)} />
            </span>
          </span>
        );
      })}
    </button>
  );
}

const kindIcons: Record<NonNullable<SymbolResult['symbol']>['kind'], LucideIcon> = {
  Function: SquareFunctionIcon,
  Method: SquareFunctionIcon,
  Class: BoxIcon,
  Struct: BoxIcon,
  Interface: ComponentIcon,
  Trait: ComponentIcon,
  Enum: ListIcon,
  Variable: VariableIcon,
  Constant: VariableIcon,
  Type: TypeIcon,
  Module: BlocksIcon,
  Macro: SquareFunctionIcon,
  Resource: BoxIcon,
  Constructor: SquareFunctionIcon,
  Property: VariableIcon,
  Impl: BlocksIcon,
};

function SymbolRow({ result, actions }: { result: SymbolResult; actions: ResultActions }) {
  const Icon = result.symbol ? kindIcons[result.symbol.kind] : SquareFunctionIcon;
  const line = result.symbol?.lines.start;
  const target: PreviewTarget = {
    kind: 'source',
    repositoryId: result.repositoryId,
    path: result.path,
    lines: line ? [line, line] : undefined,
  };
  const active = actions.isOpen(target);
  const language = result.language;
  return (
    <button
      type="button"
      data-search-match=""
      data-preview-keep
      aria-pressed={active}
      onClick={() => actions.open(target)}
      className={cn(
        'grid w-full gap-0.5 px-3 py-2 text-left transition-colors duration-150 ease-out hover:bg-accent focus-visible:-outline-offset-2',
        active && 'bg-selected shadow-[inset_2px_0_0_var(--primary-accent)] hover:bg-selected',
      )}
    >
      <span className="flex min-w-0 items-center gap-2">
        <Icon className="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
        <span className="truncate font-mono text-code font-medium">{result.symbol?.name ?? result.path}</span>
        {result.symbol && <Badge variant="outline">{result.symbol.kind.toLowerCase()}</Badge>}
        {language && (
          <span className="ml-auto flex shrink-0 items-center gap-1.5 pl-2 text-xs text-muted-foreground max-sm:hidden">
            <LanguageIcon language={language} className="size-3.5" />
            {languageName(language)}
          </span>
        )}
      </span>
      <span className="truncate pl-6 font-mono text-xs text-muted-foreground">
        {actions.repositoryName(result.repository)} / {result.path}
        {line ? `:${line}` : ''}
      </span>
    </button>
  );
}

/**
 * A repository: its name, where it is hosted, whether it is private, archived or a fork, and the package versions behind its
 * `depends_on:` matches; it opens the repository preview.
 */
function RepositoryRow({ result, actions }: { result: RepositoryResult; actions: ResultActions }) {
  const target: PreviewTarget = { kind: 'repository', repositoryId: result.repositoryId };
  const active = actions.isOpen(target);
  const details = actions.repository(result.repository);
  const badges = details
    ? ([!details.public && 'Private', details.archived && 'Archived', details.fork && 'Fork'].filter(Boolean) as string[])
    : [];
  const host = details
    ? [details.host, details.owner].filter(Boolean).join('/')
    : result.repository.slice(0, result.repository.lastIndexOf('/'));
  return (
    <div
      className={cn(
        'flex min-w-0 items-center gap-2 pr-3 transition-colors duration-150 ease-out hover:bg-accent',
        active && 'bg-selected shadow-[inset_2px_0_0_var(--primary-accent)] hover:bg-selected',
      )}
    >
      <button
        type="button"
        data-search-match=""
        data-preview-keep
        aria-pressed={active}
        onClick={() => actions.open(target)}
        className="grid min-w-0 flex-1 gap-0.5 py-2 pl-3 text-left focus-visible:-outline-offset-2"
      >
        <span className="flex min-w-0 items-center gap-2">
          <ForgeIcon provider={actions.provider(result.repository) ?? ''} className="size-4" />
          <span className="truncate font-mono text-code font-medium" title={result.repository}>
            {actions.repositoryName(result.repository)}
          </span>
          {badges.map((badge) => (
            <Badge key={badge} variant="outline">
              {badge}
            </Badge>
          ))}
        </span>
        <span className="flex min-w-0 items-center gap-2 pl-6 text-xs text-muted-foreground">
          <span className="truncate font-mono">{host}</span>
          {details?.dependencies.map((dependency) => (
            <Fragment key={dependency.value}>
              <span aria-hidden="true">·</span>
              <span className="shrink-0 font-mono">{dependencyText(dependency)}</span>
            </Fragment>
          ))}
        </span>
      </button>
      <Button
        variant="ghost"
        size="sm"
        className="shrink-0 text-muted-foreground"
        data-preview-keep
        onClick={() => actions.narrow({ kind: 'repository', repository: result.repository })}
      >
        Search in repository
      </Button>
    </div>
  );
}

/** Placeholders for three code frames while the first page loads. */
export function SkeletonRows({ count = 3, className }: { count?: number; className?: string }) {
  const bar = 'h-3 animate-pulse rounded-sm bg-muted motion-reduce:animate-none';
  return (
    <div aria-hidden="true" className={cn('grid gap-3', className)}>
      {Array.from({ length: count }, (_, index) => (
        <div key={index} className="overflow-hidden rounded-lg border">
          <div className="h-8 border-b bg-muted" />
          <div className="grid gap-2.5 py-3 pr-6 pl-14">
            {[70, 55, 80, 45, 60].slice(0, 5 - (index % 2) * 2).map((width, line) => (
              <div key={line} className={bar} style={{ width: `${width}%` }} />
            ))}
          </div>
        </div>
      ))}
    </div>
  );
}
