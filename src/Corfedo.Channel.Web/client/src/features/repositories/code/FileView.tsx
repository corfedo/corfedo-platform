import { useMemo, useState, type ReactNode, type Ref } from 'react';
import {
  BookOpenTextIcon,
  CodeIcon,
  DownloadIcon,
  ExternalLinkIcon,
  FileWarningIcon,
  LinkIcon,
  ListTreeIcon,
  SearchIcon,
  TriangleAlertIcon,
} from 'lucide-react';
import type { BrowserRepository, BrowserSourceFile } from '../../../api/generated';
import { CopyButton } from '../../../components/corfedo/CodeSnippet';
import { AskCorfedo } from '../../../components/corfedo/AskCorfedo';
import type { ContextReference } from '../../../components/corfedo/Context';
import { Markdown } from '../../../components/corfedo/Markdown';
import { SegmentedControl } from '../../../components/corfedo/SegmentedControl';
import { Button } from '@/components/ui/button';
import { Tooltip, TooltipContent, TooltipTrigger } from '@/components/ui/tooltip';
import { languageName } from '@/lib/languages';
import { decodeContent } from '../../search/data/source';
import { canonicalName, fileSize, isMarkdown, providerName, rasterType, resolveRepositoryPath } from '../model';
import { ForgeIcon } from '../parts';
import { CodeView, type CodeViewHandle, type Identifier } from './CodeView';
import { CodeLink, RepositoryImage } from './links';
import { forgeFileUrl, nameOf, type LineRange } from './url';
import { repositoryParamOf } from '../address';

/** File content decoded once: text (with replacement characters for invalid UTF-8) and whether it is binary. */
export function useFileText(file: BrowserSourceFile) {
  return useMemo(() => {
    const decoded = decodeContent(file.content);
    return { ...decoded, binary: decoded.text.slice(0, 8000).includes('\u0000') };
  }, [file.content]);
}

type Props = {
  repository: BrowserRepository;
  revision: string;
  commit?: string;
  path: string;
  file: BrowserSourceFile;
  evidence?: LineRange;
  definition?: LineRange;
  reveal?: { line: number; key: string };
  onLines: (line: number, extend: boolean) => void;
  onDefinition: (identifier: Identifier) => void;
  onUsages: (name: string) => void;
  codeHandle: Ref<CodeViewHandle>;
  onSearchInFile: () => void;
  onSymbols?: () => void;
  permalink: () => string;
  ask?: ContextReference;
};

/**
 * One file in the code frame: a header with the file facts and actions (Copy link, Download, Open on the forge, Search in file, which opens and closes the search bar),
 * and the content as code, rendered Markdown (with a Source toggle), an image, or the facts of a binary file.
 */
export function FileView(props: Props) {
  const { repository, revision, commit, path, file } = props;
  const { text, invalid, binary } = useFileText(file);
  const omitted = file.contentOmitted;
  const markdown = isMarkdown(path) && !binary && !omitted;
  const [view, setView] = useState<'rendered' | 'source'>('rendered');
  const [searching, setSearching] = useState(false);
  const image = rasterType(path);
  const language = file.language || undefined;
  const lineCount = Number(file.lineCount),
    size = Number(file.fileSizeBytes);
  const forge = repository.fileWebUrl && providerName(repository.provider);
  const forgeUrl = repository.fileWebUrl && forgeFileUrl(repository.fileWebUrl, revision, path, props.evidence);
  const code = !binary && !image && !omitted && !(markdown && view === 'rendered');
  const facts = [
    language && languageName(language),
    !binary && !omitted && `${lineCount.toLocaleString('en-US')} ${lineCount === 1 ? 'line' : 'lines'}`,
    fileSize(size),
    invalid && !binary && 'Contains invalid characters',
  ]
    .filter(Boolean)
    .join(' · ');

  return (
    <section aria-label={path} className="flex min-w-0 flex-1 flex-col overflow-clip rounded-lg border bg-card">
      <header className="sticky top-0 z-10 flex min-h-10 flex-wrap items-center gap-x-3 gap-y-1 border-b bg-muted py-1 pr-1 pl-3">
        <span className="min-w-0 truncate text-xs text-muted-foreground tabular">{facts}</span>
        {props.ask && (
          <AskCorfedo
            reference={props.ask}
            variant="ghost"
            size="sm"
            compact
            className="-ml-1.5 text-muted-foreground"
            description={`Ask about this file${props.evidence ? ' and the selected lines' : ''} in a new conversation`}
          />
        )}
        <div className="ml-auto flex flex-wrap items-center gap-0.5">
          {code && (
            <Action label="Search in file" shortcut="Ctrl F" pressed={searching} onClick={props.onSearchInFile}>
              <SearchIcon aria-hidden="true" />
            </Action>
          )}
          {props.onSymbols && code && (
            <Action label="Symbols" shortcut="s" onClick={props.onSymbols}>
              <ListTreeIcon aria-hidden="true" />
            </Action>
          )}
          {/* The view switch follows the actions that only the source view has, so switching does not move it. */}
          {markdown && (
            <SegmentedControl
              label="Markdown view"
              value={view}
              onValueChange={setView}
              className="mx-1"
              options={[
                { value: 'rendered', label: 'Rendered', icon: <BookOpenTextIcon className="size-3.5" aria-hidden="true" /> },
                { value: 'source', label: 'Source', icon: <CodeIcon className="size-3.5" aria-hidden="true" /> },
              ]}
            />
          )}
          {!binary && !image && !omitted && !file.truncated && (
            <Tooltip>
              <TooltipTrigger asChild>
                <CopyButton iconOnly label="Copy contents" text={text} />
              </TooltipTrigger>
              <TooltipContent>Copy the file contents</TooltipContent>
            </Tooltip>
          )}
          <Tooltip>
            <TooltipTrigger asChild>
              <CopyButton iconOnly label="Copy link" icon={<LinkIcon aria-hidden="true" />} text={props.permalink} />
            </TooltipTrigger>
            <TooltipContent>Copy a link to this commit{props.evidence ? ' and lines' : ''}</TooltipContent>
          </Tooltip>
          {!file.truncated && !omitted && (
            <Action label="Download" onClick={() => download(file.content, nameOf(path))}>
              <DownloadIcon aria-hidden="true" />
            </Action>
          )}
          {forgeUrl && (
            <Button asChild variant="ghost" size="sm" className="text-muted-foreground">
              <a href={forgeUrl} target="_blank" rel="noopener noreferrer">
                <ForgeIcon provider={repository.provider} className="size-3.5" />
                <span className="max-sm:sr-only">Open on {forge}</span>
                <ExternalLinkIcon className="size-3" aria-hidden="true" />
              </a>
            </Button>
          )}
        </div>
      </header>
      {file.truncated && !binary && (
        <Notice icon={<TriangleAlertIcon className="size-4 text-warning" aria-hidden="true" />}>
          Showing the first {(file.lines ? Number(file.lines.end) : lineCount).toLocaleString('en-US')} lines. The rest of this{' '}
          {fileSize(size)} file is too large to display.
        </Notice>
      )}
      {image && !file.truncated && !omitted ? (
        <div className="grid place-items-center overflow-x-auto bg-[repeating-conic-gradient(var(--muted)_0_25%,transparent_0_50%)] bg-[length:16px_16px] p-6">
          <img src={`data:${image};base64,${file.content}`} alt={nameOf(path)} className="max-w-full" />
        </div>
      ) : binary || image || omitted ? (
        <div className="flex flex-1 items-start gap-2 p-4 text-sm text-muted-foreground">
          <FileWarningIcon className="mt-0.5 size-4 shrink-0" aria-hidden="true" />
          {omitted
            ? `This ${fileSize(size)} file is too large to display.${forge ? ` Open it on ${forge} to see its contents.` : ''}`
            : binary
              ? `Binary file (${fileSize(size)}). It cannot be displayed as text.`
              : `This ${fileSize(size)} image is too large to display.`}
        </div>
      ) : markdown && view === 'rendered' ? (
        <div className="px-6 py-5 max-sm:px-4">
          <Markdown
            text={text}
            document
            className="max-w-[80ch]"
            relativeLink={(href, children) => {
              const target = resolveRepositoryPath(path, href);
              return (
                target && (
                  <CodeLink repository={repositoryParamOf(repository)} path={target} commit={commit} className="link">
                    {children}
                  </CodeLink>
                )
              );
            }}
            image={(src, alt, size) => (
              <RepositoryImage
                repositoryId={repository.repositoryId}
                revision={revision}
                documentPath={path}
                src={src}
                alt={alt}
                size={size}
              />
            )}
          />
        </div>
      ) : (
        <div
          data-context="code"
          data-repository={canonicalName(repository.forgeOrigin, repository.name)}
          data-repository-id={repository.repositoryId}
          data-revision={revision}
          data-path={path}
        >
          <CodeView
            text={text}
            language={language}
            evidence={props.evidence}
            definition={props.definition}
            reveal={props.reveal}
            onLines={props.onLines}
            onDefinition={props.onDefinition}
            onUsages={props.onUsages}
            onSearchPanel={setSearching}
            handle={props.codeHandle}
            label={`Contents of ${path}`}
          />
        </div>
      )}
    </section>
  );
}

/** A header action; `pressed` makes it a toggle that shows when it is on. */
function Action({
  label,
  shortcut,
  pressed,
  onClick,
  children,
}: {
  label: string;
  shortcut?: string;
  pressed?: boolean;
  onClick: () => void;
  children: ReactNode;
}) {
  return (
    <Tooltip>
      <TooltipTrigger asChild>
        <Button
          type="button"
          variant="ghost"
          size="icon-sm"
          aria-label={label}
          aria-keyshortcuts={shortcut?.replace(' ', '+')}
          aria-pressed={pressed}
          onClick={onClick}
          className="text-muted-foreground active:bg-foreground/10 aria-pressed:bg-foreground/10 aria-pressed:text-foreground"
        >
          {children}
        </Button>
      </TooltipTrigger>
      <TooltipContent>
        {label}
        {shortcut && <kbd className="ml-2 rounded-xs border px-1 font-mono text-xs">{shortcut}</kbd>}
      </TooltipContent>
    </Tooltip>
  );
}

function Notice({ icon, children }: { icon: ReactNode; children: ReactNode }) {
  return (
    <p role="status" className="flex items-start gap-2 border-b bg-warning-container/50 px-3 py-2 text-sm">
      {icon}
      <span>{children}</span>
    </p>
  );
}

/** Saves the file's bytes under its name. The download is typed as octet-stream so the browser never renders it in the page's origin. */
function download(base64: string, name: string) {
  const bytes = Uint8Array.from(atob(base64), (char) => char.charCodeAt(0));
  const url = URL.createObjectURL(new Blob([bytes], { type: 'application/octet-stream' }));
  const link = document.createElement('a');
  link.href = url;
  link.download = name;
  link.click();
  window.setTimeout(() => URL.revokeObjectURL(url), 1000);
}
