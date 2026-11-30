import { useEffect, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import {
  BracesIcon,
  FileCodeIcon,
  FolderGit2Icon,
  FolderIcon,
  PackageIcon,
  SearchIcon,
  ShieldAlertIcon,
  ShieldIcon,
  TextQuoteIcon,
  WorkflowIcon,
  XIcon,
} from 'lucide-react';
import type { BrowserAiContextReference } from '../../api/generated';
import { CorfedoMark } from './brand/CorfedoMark';
import { cn } from '@/lib/utils';

/**
 * Something the next message is about: quoted answer text, a source line range, a directory, a diagram node, a search (its
 * query and scope), a finding, an advisory, a package or a repository. `source` identifies it to the agent as one of the
 * user's sources and keys it in the composer:
 *
 * - `file:github.com/org/repo/src/app.ts`, with `#L3-9` for a line range
 * - `symbol:github.com/org/repo/src/app.ts#3` for the definition at a symbol ordinal
 * - `directory:github.com/org/repo/src/`
 * - `repository:github.com/org/repo`
 * - `finding:<repository ID>/<finding ID>`
 * - `advisory:GHSA-xxxx-xxxx-xxxx`
 * - `package:npm/lodash`, with `@4.17.21` for one version
 * - `quote:<text>`, `diagram:<title>:<node>` and `search:<request>` for context that is not a stored record
 *
 * `target` is its typed identity, which a message sends (the start contract); names and labels are display text only.
 */
export type ContextReference = { source: string; kind: ContextKind; label: string; title: string; target: BrowserAiContextReference };
type ContextKind = 'quote' | 'code' | 'symbol' | 'directory' | 'diagram' | 'search' | 'finding' | 'advisory' | 'package' | 'repository';

const icons = {
  quote: TextQuoteIcon,
  code: FileCodeIcon,
  symbol: BracesIcon,
  directory: FolderIcon,
  diagram: WorkflowIcon,
  search: SearchIcon,
  finding: ShieldAlertIcon,
  advisory: ShieldIcon,
  package: PackageIcon,
  repository: FolderGit2Icon,
};
const evidence = new Set<ContextKind>(['code', 'symbol', 'directory', 'finding', 'advisory', 'package', 'repository']);
const monospace = new Set<ContextKind>(['code', 'symbol', 'directory', 'search']);
const fileName = (path: string) => path.slice(path.lastIndexOf('/') + 1);
const range = (first: number, last: number) => (first === last ? `${first}` : `${first}–${last}`);

/** A file of a repository (its canonical name, such as github.com/org/repo) at the revision read, or a line range of it. */
export function fileReference(
  repository: string,
  path: string,
  lines: [number, number] | undefined,
  repositoryId: string,
  revision: string,
): ContextReference {
  const at = lines && range(...lines);
  const label = at ? `${fileName(path)}:${at}` : fileName(path);
  return {
    source: `file:${repository}/${path}${lines ? `#L${lines[0]}-${lines[1]}` : ''}`,
    kind: 'code',
    label,
    title: `${repository} / ${path}${at ? `:${at}` : ''}`,
    target: { kind: 'source', repositoryId, revision, path, startLine: lines?.[0], endLine: lines?.[1], label },
  };
}

/** A symbol's definition: its name, file, line range and ordinal in the file at the revision read. */
export function symbolReference(
  repository: string,
  name: string,
  path: string,
  lines: [number, number],
  symbolOrdinal: number,
  repositoryId: string,
  revision: string,
): ContextReference {
  return {
    source: `symbol:${repository}/${path}#${symbolOrdinal}`,
    kind: 'symbol',
    label: name,
    title: `${repository} / ${path}:${range(...lines)} ${name}`,
    target: { kind: 'symbol', repositoryId, revision, path, startLine: lines[0], endLine: lines[1], symbolOrdinal, label: name },
  };
}

/** A directory of a repository at the revision read. */
export function directoryReference(repository: string, directory: string, repositoryId: string, revision: string): ContextReference {
  const path = directory.replace(/\/+$/, '');
  return {
    source: `directory:${repository}/${path}/`,
    kind: 'directory',
    label: `${fileName(path)}/`,
    title: `${repository} / ${path}/`,
    target: { kind: 'directory', repositoryId, revision, path, label: `${fileName(path)}/` },
  };
}

/** A whole repository, by its canonical name. */
export const repositoryReference = (repository: string, repositoryId: string): ContextReference => ({
  source: `repository:${repository}`,
  kind: 'repository',
  label: fileName(repository),
  title: repository,
  target: { kind: 'repository', repositoryId, label: repository },
});

/** The longest quote a message carries (`AiContextReference.MaximumQuoteLength`). */
export const maximumQuoteLength = 4_000;
const short = (text: string, length = 80) => (text.length > length ? `${text.slice(0, length - 1)}…` : text);

/** Where quoted text or a diagram comes from: a run's answer or a user message of the same conversation. */
export type QuoteSource = { runId: string } | { messageId: string };

/** Text quoted from an answer or a message; line breaks are kept, other control characters become spaces. */
export function quoteReference(text: string, from: QuoteSource): ContextReference {
  const quoted = text
    .replace(/\r\n?/g, '\n')
    .replace(/[^\P{Cc}\n\t]/gu, ' ')
    .trim()
    .slice(0, maximumQuoteLength);
  const label = short(quoted.replace(/\s+/g, ' '));
  return {
    source: `quote:${'runId' in from ? from.runId : from.messageId}:${quoted}`,
    kind: 'quote',
    label,
    title: quoted,
    target: { kind: 'quote', text: quoted, label, ...from },
  };
}

/** A node of a diagram in an answer or a message. */
export function diagramNodeReference(title: string, node: string, from: QuoteSource): ContextReference {
  const label = short(node.replace(/\s+/g, ' ').trim(), 512);
  return {
    source: `diagram:${'runId' in from ? from.runId : from.messageId}:${title}:${label}`,
    kind: 'diagram',
    label,
    title: `${title} → ${label}`,
    target: { kind: 'diagram_node', title, label, ...from },
  };
}

const kindNames: Record<ContextKind, string> = {
  quote: 'Quote',
  code: 'File',
  symbol: 'Symbol',
  directory: 'Directory',
  diagram: 'Diagram node',
  search: 'Search',
  finding: 'Finding',
  advisory: 'Advisory',
  package: 'Package',
  repository: 'Repository',
};
const sentKinds: Record<BrowserAiContextReference['kind'], ContextKind> = {
  repository: 'repository',
  source: 'code',
  symbol: 'symbol',
  directory: 'directory',
  quote: 'quote',
  diagram_node: 'diagram',
  search: 'search',
  finding: 'finding',
  advisory: 'advisory',
  package: 'package',
};

/** How a reference a message was sent with shows: its kind, label and, as the tooltip, what it points at. */
export function sentReference(target: BrowserAiContextReference): Pick<ContextReference, 'kind' | 'label' | 'title'> {
  const kind = sentKinds[target.kind];
  const lines = target.startLine != null ? `:${range(Number(target.startLine), Number(target.endLine ?? target.startLine))}` : '';
  const at =
    target.kind === 'diagram_node'
      ? `${target.label} in ${target.title || 'a diagram'}`
      : target.kind === 'quote'
        ? target.text || target.label
        : target.path
          ? `${target.path}${lines}`
          : target.label;
  return { kind, label: target.label, title: `${kindNames[kind]}: ${at}` };
}

/**
 * A context reference: above the composer text with a remove button, and on a sent message without one. Source line ranges and
 * directories are evidence; quoted answer text, diagram nodes and searches are not retrieved content, so their chips are neutral.
 */
export function ContextChip({
  reference,
  onRemove,
}: {
  reference: Pick<ContextReference, 'kind' | 'label' | 'title'>;
  onRemove?: () => void;
}) {
  const Icon = icons[reference.kind];
  return (
    <span
      title={reference.title}
      className={cn(
        'inline-flex h-7 max-w-72 items-center gap-1 rounded-sm pl-1.5 text-xs',
        onRemove ? 'pr-0.5' : 'pr-1.5',
        evidence.has(reference.kind) ? 'bg-evidence text-evidence-foreground' : 'border bg-card text-foreground',
      )}
    >
      <Icon className="size-3.5 shrink-0" aria-hidden="true" />
      <span className="sr-only">{kindNames[reference.kind]}: </span>
      <span className={cn('truncate', monospace.has(reference.kind) && 'font-mono')}>{reference.label}</span>
      {onRemove && (
        <button
          type="button"
          onClick={onRemove}
          aria-label={`Remove ${reference.label}`}
          className="grid size-6 shrink-0 place-items-center rounded-xs hover:bg-current/10"
        >
          <XIcon className="size-3.5" aria-hidden="true" />
        </button>
      )}
    </span>
  );
}

/**
 * The floating "Ask Corfedo" button above `anchor` (a viewport rectangle). It is rendered into `container`, the
 * open dialog when there is one, and keeps the text selection when pressed. With `autoFocus` it takes focus when shown, for a
 * keyboard choice; Escape, Tab and Shift+Tab then call `onLeave`, which returns focus to what was chosen.
 */
export function ContextAction({
  anchor,
  container = document.body,
  autoFocus = false,
  onAsk,
  onLeave,
}: {
  anchor: DOMRect;
  container?: HTMLElement;
  autoFocus?: boolean;
  onAsk: () => void;
  onLeave?: () => void;
}) {
  const button = useRef<HTMLButtonElement>(null);
  useEffect(() => {
    if (autoFocus) button.current?.focus({ preventScroll: true });
  }, [autoFocus]);
  // A transformed container (a centered dialog) is the containing block for fixed positioning.
  const origin = getComputedStyle(container).transform === 'none' ? { left: 0, top: 0 } : container.getBoundingClientRect();
  const below = anchor.top < 56;
  const left = Math.min(Math.max(anchor.left + anchor.width / 2, 72), window.innerWidth - 72) - origin.left;
  const top = (below ? anchor.bottom + 8 : anchor.top - 8) - origin.top;
  return createPortal(
    <button
      ref={button}
      type="button"
      data-context-action
      onMouseDown={(event) => event.preventDefault()}
      onClick={onAsk}
      style={{ left, top }}
      onKeyDown={(event) => {
        if (onLeave && (event.key === 'Escape' || event.key === 'Tab')) {
          event.preventDefault();
          event.stopPropagation();
          onLeave();
        }
      }}
      className={cn(
        'fixed z-50 flex h-8 -translate-x-1/2 items-center gap-1 rounded-md bg-foreground px-2.5 text-xs font-medium text-background shadow-md',
        'hover:bg-foreground/90 focus-visible:outline-offset-2',
        !below && '-translate-y-full',
      )}
    >
      <CorfedoMark className="size-3.5" />
      Ask Corfedo
    </button>,
    container,
  );
}

const elementOf = (node: Node | null) => (node instanceof Element ? node : (node?.parentElement ?? null));

/**
 * The reference for the current selection when it lies within one `data-context` region: `text` regions (with `data-run` or
 * `data-message`) give a quote; `code` regions (with `data-repository`, `data-repository-id`, `data-revision`, `data-path` and rows
 * carrying `data-line`) give the selected line range.
 * Selections touching a diagram give none: diagram nodes are referenced by selecting the node itself.
 */
function selectedReference(selection: Selection): { reference: ContextReference; anchor: DOMRect; container?: HTMLElement } | undefined {
  if (selection.isCollapsed || selection.rangeCount === 0) return undefined;
  const text = selection.toString().trim();
  const region = elementOf(selection.anchorNode)?.closest<HTMLElement>('[data-context]');
  if (!text || !region || region !== elementOf(selection.focusNode)?.closest('[data-context]')) return undefined;
  if ([selection.anchorNode, selection.focusNode].some((node) => elementOf(node)?.closest('.corfedo-diagram'))) return undefined;
  const anchor = selection.getRangeAt(0).getBoundingClientRect();
  const container = region.closest<HTMLElement>('[role="dialog"]') ?? undefined;
  if (region.dataset.context === 'code') {
    const lines = [selection.anchorNode, selection.focusNode]
      .map((node) => Number(elementOf(node)?.closest<HTMLElement>('[data-line]')?.dataset.line))
      .filter(Number.isFinite);
    if (lines.length === 0) return undefined;
    const [first, last] = [Math.min(...lines), Math.max(...lines)];
    const { repository = '', repositoryId, revision, path = '' } = region.dataset;
    if (!repositoryId || !revision) return undefined;
    return { anchor, container, reference: fileReference(repository, path, [first, last], repositoryId, revision) };
  }
  const { run, message } = region.dataset;
  const from = run ? { runId: run } : message ? { messageId: message } : undefined;
  return from && { anchor, container, reference: quoteReference(text, from) };
}

/** Shows "Ask Corfedo" over a text or code selection inside a `data-context` region. */
export function SelectionContextAction({ onAsk }: { onAsk: (reference: ContextReference) => void }) {
  const [selected, setSelected] = useState<ReturnType<typeof selectedReference>>();
  useEffect(() => {
    const update = () => {
      const selection = document.getSelection();
      setSelected(selection ? selectedReference(selection) : undefined);
    };
    const clear = () => setSelected(undefined);
    const collapse = () => {
      if (document.getSelection()?.isCollapsed) clear();
    };
    document.addEventListener('pointerup', update);
    document.addEventListener('keyup', update);
    document.addEventListener('selectionchange', collapse);
    document.addEventListener('scroll', clear, true);
    return () => {
      document.removeEventListener('pointerup', update);
      document.removeEventListener('keyup', update);
      document.removeEventListener('selectionchange', collapse);
      document.removeEventListener('scroll', clear, true);
    };
  }, []);
  if (!selected) return null;
  return (
    <ContextAction
      anchor={selected.anchor}
      container={selected.container}
      onAsk={() => {
        onAsk(selected.reference);
        document.getSelection()?.removeAllRanges();
        setSelected(undefined);
      }}
    />
  );
}
