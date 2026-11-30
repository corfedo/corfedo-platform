import { lazy, Suspense, useMemo, useState, type ReactNode } from 'react';
import { useInfiniteQuery, useQuery } from '@tanstack/react-query';
import { EllipsisIcon, FolderTreeIcon, HistoryIcon, LinkIcon, SearchIcon } from 'lucide-react';
import { Link, useNavigate } from '@tanstack/react-router';
import { useSecurityScope } from '../../../app/context';
import { AskCorfedoAction } from '../../../components/corfedo/AskCorfedo';
import { CopyButton } from '../../../components/corfedo/CodeSnippet';
import { directoryReference, fileReference, repositoryReference } from '../../../components/corfedo/Context';
import { lineRange } from '../../../components/corfedo/Evidence';
import { PreviewAction, PreviewPanel } from '../../../components/corfedo/PreviewPanel';
import { Loading } from '../../../components/Primitives';
import { repositoryQuery, treePagesQuery } from '../../repositories/data/queries';
import { canonicalName, fileSize, forgeHostOf } from '../../repositories/model';
import { ForgeIcon } from '../../repositories/parts';
import { CodeLink } from '../../repositories/code/links';
import { formatLines } from '../../repositories/code/url';
import { browsable } from '../../repositories/repository/context';
import { Facts, NotIndexed, Readme } from '../../repositories/repository/OverviewPage';
import { fileQuery } from '../data/queries';
import { languageName } from '@/lib/languages';
import type { ByteRange } from '../model';
import { textLines, utf16Ranges } from '../ranges';
import type { Narrowing } from '../query/edit';
import type { PreviewTarget } from '../url';
import { Button } from '@/components/ui/button';
import { FileTypeIcon } from '@/lib/code-icons/CodeIcons';
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuTrigger } from '@/components/ui/dropdown-menu';
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip';
import { repositoryParam, repositoryParamOf } from '../../repositories/address';

const context = 20;
// CodeMirror loads with the first source preview, not with every page that has a preview.
const CodeView = lazy(() => import('../../repositories/code/CodeView').then((module) => ({ default: module.CodeView })));
const fileName = (path: string) => path.slice(path.lastIndexOf('/') + 1);
const directoryOf = (path: string) => (path.includes('/') ? path.slice(0, path.lastIndexOf('/')) : '');

export type SearchPreviewProps = {
  target: PreviewTarget;
  /** Shows a file whole at first, scrolled to its lines, instead of the lines around them. */
  whole?: boolean;
  /** Match ranges over the previewed file from the current results, as UTF-8 byte offsets. */
  matches?: ByteRange[];
  onNavigate: (target: PreviewTarget) => void;
  onBack?: () => void;
  onClose: () => void;
  onScope: (narrowing: Narrowing) => void;
  /** The name shown for a repository as the search results show it; the canonical name without it. */
  repositoryName?: (canonical: string) => string;
};

/** The preview of a search result or reference: a file at the matched lines, a directory's listing or a repository. */
export function SearchPreview(props: SearchPreviewProps) {
  return props.target.kind === 'source' ? (
    <SourcePreview {...props} target={props.target} />
  ) : props.target.kind === 'directory' ? (
    <DirectoryPreview {...props} target={props.target} />
  ) : (
    <RepositoryPreview {...props} target={props.target} />
  );
}

const copyLink = (
  <Tooltip>
    <TooltipTrigger asChild>
      <CopyButton iconOnly label="Copy link" icon={<LinkIcon aria-hidden="true" />} text={() => window.location.href} />
    </TooltipTrigger>
    <TooltipContent>Copy link</TooltipContent>
  </Tooltip>
);
const short = (revision?: string) => revision?.slice(0, 7);
/** A file or directory read at a commit other than the indexed one, with a way to the current version. */
const pinnedNotice = (revision: string | undefined, onCurrent: () => void) => (
  <p role="status" className="flex flex-wrap items-center gap-x-2 gap-y-1 rounded-lg border bg-info-container/40 px-3 py-2 text-sm">
    <HistoryIcon className="size-4 shrink-0 text-info" aria-hidden="true" />
    <span>
      Viewing commit <span className="font-mono text-code">{short(revision)}</span>, not the indexed commit.
    </span>
    <button type="button" className="font-medium link" onClick={onCurrent}>
      Open current
    </button>
  </p>
);

function SourcePreview({
  target,
  whole: wholeFirst = false,
  matches,
  onScope,
  ...panel
}: SearchPreviewProps & { target: Extract<PreviewTarget, { kind: 'source' }> }) {
  const scope = useSecurityScope();
  const file = useQuery(fileQuery(scope, target.repositoryId, target.path, target.commit));
  // A file read at a commit names the published build only through the repository.
  const published = useQuery({ ...repositoryQuery(scope, target.repositoryId), enabled: !!target.commit }).data?.publishedCommit;
  const pinned = !!target.commit && file.data?.status === 'Found' && !!published && file.data.revision !== published;
  const current = { ...target, commit: undefined };
  // The canonical name, known once the read returns.
  const repository = file.data?.repository;
  const [whole, setWhole] = useState(wholeFirst);
  const omitted = file.data?.status === 'Found' && file.data.contentOmitted;
  const text = file.data?.status === 'Found' && !file.data.contentOmitted ? file.data.text : undefined;
  const decoded = useMemo(() => (text === undefined ? undefined : textLines(text, 1, []).lines), [text]);
  const matchRanges = useMemo(() => (text === undefined ? undefined : utf16Ranges(text, matches ?? [])), [text, matches]);
  const lines = target.lines;
  const total = decoded?.length ?? 0;
  const excerpt = whole || !lines ? undefined : { start: Math.max(1, lines[0] - context), end: Math.min(total, lines[1] + context) };
  const ask =
    repository && file.data?.revision ? fileReference(repository, target.path, lines, target.repositoryId, file.data.revision) : undefined;
  const partial = !!excerpt && (excerpt.start > 1 || excerpt.end < total);
  return (
    <PreviewPanel
      {...panel}
      icon={<FileTypeIcon path={target.path} />}
      title={fileName(target.path)}
      provenance={
        <LinkedSourcePath
          repository={repository}
          repositoryId={target.repositoryId}
          path={target.path}
          lines={lines}
          commit={target.commit}
        />
      }
      actions={
        <>
          {ask && <AskCorfedoAction reference={ask} description={lines ? 'Ask about these lines' : 'Ask about this file'} />}
          {decoded && (
            <Tooltip>
              <TooltipTrigger asChild>
                <CopyButton
                  iconOnly
                  label={lines ? 'Copy lines' : 'Copy file'}
                  text={() => (lines ? decoded.slice(lines[0] - 1, lines[1]) : decoded).join('\n')}
                />
              </TooltipTrigger>
              <TooltipContent>{lines ? 'Copy lines' : 'Copy file'}</TooltipContent>
            </Tooltip>
          )}
          {copyLink}
          {repository && (
            <MoreActions label="More file actions">
              {directoryOf(target.path) && (
                <DropdownMenuItem onSelect={() => onScope({ kind: 'directory', repository, path: directoryOf(target.path) })}>
                  Search in this directory
                </DropdownMenuItem>
              )}
              <DropdownMenuItem onSelect={() => onScope({ kind: 'repository', repository })}>Search in this repository</DropdownMenuItem>
              <DropdownMenuItem asChild>
                <Link
                  to="/repositories/$repository"
                  params={{ repository: repositoryParam({ repositoryId: target.repositoryId, name: repository }) }}
                >
                  Open repository
                </Link>
              </DropdownMenuItem>
            </MoreActions>
          )}
        </>
      }
      notice={pinned && pinnedNotice(file.data!.revision, () => panel.onNavigate(current))}
      toolbar={
        file.data?.status === 'Found' && (
          <>
            <span className="text-xs text-muted-foreground">
              {[
                file.data.language && languageName(file.data.language),
                omitted
                  ? fileSize(file.data.sizeBytes)
                  : `${file.data.lineCount.toLocaleString('en-US')} ${file.data.lineCount === 1 ? 'line' : 'lines'}`,
              ]
                .filter(Boolean)
                .join(' · ')}
              {file.data.revision && (
                <>
                  {' '}
                  · <span className="font-mono">{short(file.data.revision)}</span>
                </>
              )}
              {file.data.truncated && ' · Truncated'}
              {file.data.invalid && ' · Contains invalid characters'}
            </span>
            {(partial || whole) && lines && (
              <Button variant="ghost" size="sm" className="ml-auto text-muted-foreground" onClick={() => setWhole(!whole)}>
                {whole ? 'Show lines around the match' : 'Show whole file'}
              </Button>
            )}
          </>
        )
      }
    >
      {file.isPending ? (
        <Loading className="px-4">Loading file…</Loading>
      ) : file.isError ? (
        <p className="px-4 py-3 text-danger" role="alert">
          The file could not be loaded.
        </p>
      ) : file.data.status === 'Unavailable' ? (
        <p className="px-4 py-3 text-muted-foreground">The file is unavailable right now. Try again later.</p>
      ) : file.data.status === 'Stale' ? (
        <div className="grid justify-items-start gap-2 px-4 py-3">
          <p>This revision is no longer available.</p>
          <p className="text-sm text-muted-foreground">The current version may differ, including its line numbers.</p>
          <button type="button" className="text-sm font-medium link" onClick={() => panel.onNavigate(current)}>
            Open current version
          </button>
        </div>
      ) : omitted ? (
        <p className="px-4 py-3 text-muted-foreground">This {fileSize(file.data.sizeBytes)} file is too large to show here.</p>
      ) : text === undefined ? (
        <p className="px-4 py-3 text-muted-foreground">This file is not in the current index.</p>
      ) : (
        <div
          data-context="code"
          data-repository={file.data.repository}
          data-repository-id={target.repositoryId}
          data-revision={file.data.revision}
          data-path={file.data.path}
        >
          <Suspense fallback={<Loading className="px-4">Loading file…</Loading>}>
            <CodeView
              text={text}
              language={file.data.language || undefined}
              evidence={lines && { start: lines[0], end: lines[1] }}
              excerpt={excerpt}
              matches={matchRanges}
              reveal={lines && { line: lines[0], key: `${lines[0]}-${lines[1]}-${excerpt ? 'excerpt' : 'whole'}` }}
              label={`Contents of ${file.data.path}`}
            />
          </Suspense>
        </div>
      )}
    </PreviewPanel>
  );
}

/**
 * The previewed file's provenance in path typography: the repository links to its overview, the path to the file in the code browser at
 * the previewed lines and commit.
 */
function LinkedSourcePath({
  repository,
  repositoryId,
  path,
  lines,
  commit,
}: {
  repository?: string;
  repositoryId: string;
  path: string;
  lines?: [number, number];
  commit?: string;
}) {
  const directory = path.slice(0, path.lastIndexOf('/') + 1);
  const address = repositoryParam({ repositoryId, name: repository ?? repositoryId });
  return (
    <span className="min-w-0 truncate font-mono text-code text-xs text-muted-foreground">
      {repository && (
        <>
          <Link to="/repositories/$repository" params={{ repository: address }} className="hover:text-foreground hover:underline">
            {repository}
          </Link>{' '}
          /{' '}
        </>
      )}
      <CodeLink
        repository={address}
        path={path}
        commit={commit}
        search={lines && { lines: formatLines({ start: lines[0], end: lines[1] }) }}
        className="hover:underline"
      >
        {directory}
        <span className="text-foreground">
          {fileName(path)}
          {lines && `:${lineRange(lines)}`}
        </span>
      </CodeLink>
    </span>
  );
}

/**
 * A directory's listing: its folders, then its files, from the code
 * browser's tree listing at the published build or the pinned commit. A folder or file opens in the panel, with Back returning here.
 */
function DirectoryPreview({
  target,
  onNavigate,
  onScope,
  ...panel
}: SearchPreviewProps & { target: Extract<PreviewTarget, { kind: 'directory' }> }) {
  const scope = useSecurityScope();
  const listing = useInfiniteQuery(treePagesQuery(scope, target.repositoryId, target.commit, target.path));
  const first = listing.data?.pages[0];
  const published = useQuery({ ...repositoryQuery(scope, target.repositoryId), enabled: !!target.commit }).data?.publishedCommit;
  const pinned = !!target.commit && first?.status === 'Found' && !!published && first.revision !== published;
  const current = { ...target, commit: undefined };
  // The canonical name, known once the listing returns.
  const repository = first?.repository;
  const entries = listing.data?.pages.flatMap((page) => page.entries) ?? [];
  const address = repositoryParam({ repositoryId: target.repositoryId, name: repository ?? target.repositoryId });
  const ask =
    repository && first?.revision && target.path
      ? directoryReference(repository, target.path, target.repositoryId, first.revision)
      : undefined;
  const items = `${entries.length.toLocaleString('en-US')}${listing.hasNextPage ? '+' : ''} ${entries.length === 1 && !listing.hasNextPage ? 'item' : 'items'}`;
  return (
    <PreviewPanel
      {...panel}
      icon={<FileTypeIcon path={target.path || '.'} directory open />}
      title={target.path ? fileName(target.path) : 'Repository root'}
      provenance={
        <span className="min-w-0 truncate font-mono text-code text-xs text-muted-foreground">
          {repository && (
            <>
              <Link to="/repositories/$repository" params={{ repository: address }} className="hover:text-foreground hover:underline">
                {repository}
              </Link>{' '}
              /{' '}
            </>
          )}
          <CodeLink repository={address} path={target.path} commit={target.commit} className="hover:underline">
            <span className="text-foreground">{target.path ? `${target.path}/` : ''}</span>
          </CodeLink>
        </span>
      }
      actions={
        <>
          {repository && (
            <PreviewAction
              label={target.path ? 'Search in this folder' : 'Search in this repository'}
              onClick={() =>
                onScope(target.path ? { kind: 'directory', repository, path: target.path } : { kind: 'repository', repository })
              }
            >
              <SearchIcon />
            </PreviewAction>
          )}
          {ask && <AskCorfedoAction reference={ask} description="Ask about this folder" />}
          {copyLink}
        </>
      }
      notice={pinned && pinnedNotice(first!.revision ?? undefined, () => onNavigate(current))}
      toolbar={
        first?.status === 'Found' &&
        entries.length > 0 && (
          <span className="text-xs text-muted-foreground">
            {items}
            {first.revision && (
              <>
                {' '}
                · <span className="font-mono">{short(first.revision)}</span>
              </>
            )}
          </span>
        )
      }
    >
      {!listing.data ? (
        listing.isError ? (
          <p className="px-4 py-3 text-danger" role="alert">
            The folder could not be loaded.
          </p>
        ) : (
          <Loading className="px-4">Loading folder…</Loading>
        )
      ) : first?.status === 'Unavailable' ? (
        <p className="px-4 py-3 text-muted-foreground">The folder is unavailable right now. Try again later.</p>
      ) : first?.status === 'Stale' ? (
        <div className="grid justify-items-start gap-2 px-4 py-3">
          <p>This revision is no longer available.</p>
          <button type="button" className="text-sm font-medium link" onClick={() => onNavigate(current)}>
            Open current version
          </button>
        </div>
      ) : entries.length === 0 ? (
        <p className="px-4 py-3 text-muted-foreground">This folder is not in the current index.</p>
      ) : (
        <div className="grid px-4 py-3">
          <ul aria-label={target.path ? `Contents of ${target.path}` : 'Repository root'} className="grid">
            {entries.map((entry) => (
              <li key={entry.path}>
                <button
                  type="button"
                  onClick={() =>
                    onNavigate(
                      entry.directory
                        ? { kind: 'directory', repositoryId: target.repositoryId, path: entry.path, commit: target.commit }
                        : { kind: 'source', repositoryId: target.repositoryId, path: entry.path, commit: target.commit },
                    )
                  }
                  className="-mx-2 flex h-8 w-[calc(100%+1rem)] items-center gap-2 rounded-md px-2 text-left hover:bg-accent focus-visible:-outline-offset-2 pointer-coarse:h-10"
                >
                  <FileTypeIcon path={entry.path} directory={entry.directory} />
                  <span className="min-w-0 flex-1 truncate font-mono text-code">{fileName(entry.path)}</span>
                  {!entry.directory && <span className="text-xs text-muted-foreground tabular">{fileSize(Number(entry.sizeBytes))}</span>}
                </button>
              </li>
            ))}
          </ul>
          {listing.isFetchNextPageError ? (
            <p className="flex h-8 items-center gap-2 text-sm text-danger">
              The next entries could not be loaded.
              <button type="button" className="link" onClick={() => void listing.fetchNextPage()}>
                Retry
              </button>
            </p>
          ) : (
            listing.hasNextPage && (
              <Button
                variant="ghost"
                size="sm"
                className="-ml-2 w-fit text-muted-foreground"
                disabled={listing.isFetchingNextPage}
                onClick={() => void listing.fetchNextPage()}
              >
                {listing.isFetchingNextPage ? 'Loading more…' : 'Show more'}
              </Button>
            )
          )}
        </div>
      )}
    </PreviewPanel>
  );
}

/**
 * The repository panel: what the backend knows of the repository and the README of its published build,
 * with Search in repository, Browse code and Ask Corfedo.
 */
function RepositoryPreview({ target, onScope, ...panel }: SearchPreviewProps & { target: Extract<PreviewTarget, { kind: 'repository' }> }) {
  const scope = useSecurityScope();
  const navigate = useNavigate();
  const repository = useQuery(repositoryQuery(scope, target.repositoryId));
  const data = repository.data;
  const canonical = data && canonicalName(data.forgeOrigin, data.name);
  return (
    <PreviewPanel
      {...panel}
      icon={<ForgeIcon provider={data?.provider ?? ''} className="size-4" />}
      title={data?.name ?? 'Repository'}
      provenance={data && <span className="font-mono">{forgeHostOf(data.forgeOrigin)}</span>}
      actions={
        data &&
        canonical && (
          <>
            <PreviewAction label="Search in repository" onClick={() => onScope({ kind: 'repository', repository: canonical })}>
              <SearchIcon />
            </PreviewAction>
            {browsable(data) && (
              <PreviewAction
                label="Browse code"
                onClick={() =>
                  void navigate({ to: '/repositories/$repository/code/$', params: { repository: repositoryParamOf(data), _splat: '' } })
                }
              >
                <FolderTreeIcon />
              </PreviewAction>
            )}
            <AskCorfedoAction reference={repositoryReference(canonical, data.repositoryId)} description="Ask about this repository" />
          </>
        )
      }
    >
      {repository.isPending ? (
        <Loading className="px-4">Loading repository…</Loading>
      ) : repository.isError ? (
        <p className="px-4 py-3 text-danger" role="alert">
          The repository could not be loaded.
        </p>
      ) : (
        <div className="grid gap-5 px-4 py-4">
          <Facts repository={data!} />
          <div className="border-t pt-4">
            {browsable(data!) ? <Readme repository={data!} size="sm" /> : <NotIndexed repository={data!} />}
          </div>
        </div>
      )}
    </PreviewPanel>
  );
}

function MoreActions({ label, children }: { label: string; children: ReactNode }) {
  return (
    <DropdownMenu>
      <DropdownMenuTrigger asChild>
        <Button variant="ghost" size="icon-sm" className="text-muted-foreground" aria-label={label}>
          <EllipsisIcon />
        </Button>
      </DropdownMenuTrigger>
      <DropdownMenuContent align="end">{children}</DropdownMenuContent>
    </DropdownMenu>
  );
}
