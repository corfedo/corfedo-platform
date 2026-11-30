import type { BrowserConversationSourceFilter } from '../../api/generated';
import { oneOf } from '../../routes/search';
import { referencePreview } from '../references/ReferencePreview';
import { base64url } from '../search/url';

/*
 * Conversation URL state. Invalid values are dropped to their defaults.
 */

/** Bounds of `ListConversationsRequest`: a title filter of at most 200 characters without control characters, a cursor of at most 200. */
const maximumQuery = 200;
const cursor = /^[A-Za-z0-9_-]{1,200}$/;
const control = /[\u0000-\u001f\u007f-\u009f]/;

const text = (value: unknown) => (typeof value === 'string' ? value : undefined);

/** Where the listed threads started; without a value `/threads` lists Web threads. */
export const sources = ['web', 'slack', 'teams', 'api', 'all'] as const;
export type ThreadSource = (typeof sources)[number];

/** `/threads`: the source and title filters and the page cursor. */
export type ThreadsSearch = { source?: ThreadSource; q?: string; cursor?: string };
export function threadsSearch(search: Record<string, unknown>): ThreadsSearch {
  const q = text(search.q)?.trim();
  return {
    source: oneOf(sources, search.source),
    q: q && q.length <= maximumQuery && !control.test(q) ? q : undefined,
    cursor: typeof search.cursor === 'string' && cursor.test(search.cursor) ? search.cursor : undefined,
  };
}

/** The Web API source filter of a list's URL state. */
export const sourceFilter = (source: ThreadSource | undefined): BrowserConversationSourceFilter =>
  source === 'slack' ? 'Slack' : source === 'teams' ? 'Teams' : source === 'api' ? 'Api' : source === 'all' ? 'All' : 'Web';

const sourcesList = /^sources\.([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$/i;
/** The preview item listing the sources of an answer's run. */
export const sourcesToken = (runId: string) => `sources.${runId}`;
/** The run whose sources `token` lists; undefined for any other item. */
export const sourcesRunOf = (token: string | undefined) => (token ? sourcesList.exec(token)?.[1] : undefined);

/** A version of a conversation file, as the preview names it. */
export type FileVersion = { path: string; version: number };

const filePrefix = 'file.';
// A path's bound on the server; its token, base64url of the path and version, stays within twice that.
const maximumPath = 1024,
  maximumFileToken = 2 * maximumPath;
/** The preview item showing a version of a file of the thread: `file.` and base64url of `{"p": path, "v": version}`. */
export const fileToken = (file: FileVersion) => `${filePrefix}${base64url.encode(JSON.stringify({ p: file.path, v: file.version }))}`;
/** The file version `token` names; undefined for any other item. */
export function fileOf(token: string | undefined): FileVersion | undefined {
  if (!token?.startsWith(filePrefix) || token.length > maximumFileToken) return undefined;
  let identity: unknown;
  try {
    identity = JSON.parse(base64url.decode(token.slice(filePrefix.length)) ?? '');
  } catch {
    return undefined;
  }
  const { p, v } = (identity ?? {}) as Record<string, unknown>;
  return typeof p === 'string' && p.length > 0 && p.length <= maximumPath && !control.test(p) && Number.isInteger(v) && (v as number) >= 1
    ? { path: p, version: v as number }
    : undefined;
}

/** `/threads/:threadId`: the open preview (a reference token, the Sources list of a run or a file version) and the Files view (`tab=files`). */
export type ThreadSearch = { preview?: string; tab?: 'files' };
export function threadSearch(search: Record<string, unknown>): ThreadSearch {
  const preview = referencePreview(search.preview);
  const other = typeof search.preview === 'string' && (sourcesRunOf(search.preview) || fileOf(search.preview)) ? search.preview : undefined;
  return { preview: preview ?? other, tab: search.tab === 'files' ? 'files' : undefined };
}
