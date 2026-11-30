import type { BrowserRepositoryFileWebUrl } from '../../../api/generated';

/*
 * Code browser URL state. `commit` pins a full commit SHA (absent:
 * the published build), `lines` a 1-based inclusive line range (`40` or `40-58`), `symbol` a file symbol's ordinal. Invalid values
 * are dropped.
 */
export type CodeSearch = { commit?: string; lines?: string; symbol?: string };
export type LineRange = { start: number; end: number };

const commitPattern = /^([0-9a-f]{40}|[0-9a-f]{64})$/;
const linesPattern = /^([1-9][0-9]{0,8})(?:-([1-9][0-9]{0,8}))?$/;

const text = (value: unknown) => (typeof value === 'string' ? value : undefined);

export function codeSearch(search: Record<string, unknown>): CodeSearch {
  const commit = text(search.commit)?.toLowerCase();
  const lines = parseLines(text(search.lines));
  const symbol = text(search.symbol);
  return {
    commit: commit && commitPattern.test(commit) ? commit : undefined,
    lines: lines && formatLines(lines),
    symbol: symbol && /^(0|[1-9][0-9]{0,8})$/.test(symbol) ? symbol : undefined,
  };
}

/** A `lines` value as a range; a reversed range is put in order. */
export function parseLines(value: string | number | undefined): LineRange | undefined {
  const match = value !== undefined && linesPattern.exec(String(value));
  if (!match) return undefined;
  const first = Number(match[1]),
    second = match[2] ? Number(match[2]) : first;
  return { start: Math.min(first, second), end: Math.max(first, second) };
}

export const formatLines = ({ start, end }: LineRange) => (start === end ? String(start) : `${start}-${end}`);

/** The range from a gutter click: a plain click selects one line, Shift extends from the selection's anchor. */
export function extendLines(current: LineRange | undefined, line: number, extend: boolean): LineRange {
  if (!extend || !current) return { start: line, end: line };
  return line < current.start ? { start: line, end: current.end } : { start: current.start, end: line };
}

/** The lines in the evidence or definition range, in order and within the file, with the layers each belongs to. */
export function layeredLines({ evidence, definition }: { evidence?: LineRange; definition?: LineRange }, lineCount: number) {
  const within = (range: LineRange | undefined, line: number) => !!range && line >= range.start && line <= range.end;
  const lines = new Set<number>();
  for (const range of [evidence, definition])
    if (range) for (let line = Math.max(1, range.start); line <= Math.min(lineCount, range.end); line++) lines.add(line);
  return [...lines]
    .sort((left, right) => left - right)
    .map((line) => ({ line, evidence: within(evidence, line), definition: within(definition, line) }));
}

/**
 * The forge URL of a file at a commit, or of its lines, from the repository's URL patterns. Undefined when the commit is not a full
 * SHA or a path segment is empty, "." or "..".
 */
export function forgeFileUrl(patterns: BrowserRepositoryFileWebUrl, commit: string, path: string, lines?: LineRange) {
  const segments = path.split('/');
  if (!commitPattern.test(commit) || segments.some((segment) => segment === '' || segment === '.' || segment === '..')) return undefined;
  const values: Record<string, string> = {
    commit,
    path: segments.map(encodeURIComponent).join('/'),
    start: String(lines?.start ?? ''),
    end: String(lines?.end ?? ''),
  };
  return (lines ? patterns.lines : patterns.file).replace(/\{(commit|path|start|end)\}/g, (_, name: string) => values[name]);
}

/** The parent directory of a repository path; the root is ''. */
export const parentOf = (path: string) => (path.includes('/') ? path.slice(0, path.lastIndexOf('/')) : '');
export const nameOf = (path: string) => path.slice(path.lastIndexOf('/') + 1);
/** Every ancestor directory of `path`, outermost first, without the root. */
export function ancestorsOf(path: string) {
  const segments = path.split('/');
  return segments.slice(0, -1).map((_, index) => segments.slice(0, index + 1).join('/'));
}
