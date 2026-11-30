import { oneOf } from '../../routes/search';
import { buildTokens, statusTokens, type BuildToken, type StatusToken } from './model';

const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const cursor = /^[A-Za-z0-9_-]{1,512}$/;

export const directorySorts = ['name', 'indexed', 'committed'] as const;
// The forge-flag filters use the values of the code search qualifiers: `only` keeps the flagged repositories, `no` the others.
export const flagTokens = ['only', 'no'] as const;
export type FlagToken = (typeof flagTokens)[number];
export const visibilityTokens = ['public', 'private'] as const;
export const indexingTokens = ['on', 'off'] as const;
export type IndexingToken = (typeof indexingTokens)[number];
export type VisibilityToken = (typeof visibilityTokens)[number];
// `q` matches a substring of the canonical name; `source` is a forge connection ID; `status` is one status token; `build` is the state of a
// current build that is not the published one; `archived`, `fork` and `visibility` are the forge's flags; `indexing` is whether indexing is
// turned on; `sort` is name (the default) or the
// last indexed build first; `gone` lists only the repositories no longer found on their forge.
export type DirectorySearch = {
  q?: string;
  source?: string;
  status?: StatusToken;
  build?: BuildToken;
  archived?: FlagToken;
  fork?: FlagToken;
  visibility?: VisibilityToken;
  indexing?: IndexingToken;
  sort?: (typeof directorySorts)[number];
  gone?: 'true';
  cursor?: string;
};
export function directorySearch(search: Record<string, unknown>): DirectorySearch {
  return {
    q: typeof search.q === 'string' && search.q.trim().length > 0 && search.q.length <= 256 ? search.q : undefined,
    source: typeof search.source === 'string' && uuid.test(search.source) ? search.source.toLowerCase() : undefined,
    status: oneOf(statusTokens, search.status),
    build: oneOf(buildTokens, search.build),
    archived: oneOf(flagTokens, search.archived),
    fork: oneOf(flagTokens, search.fork),
    visibility: oneOf(visibilityTokens, search.visibility),
    indexing: oneOf(indexingTokens, search.indexing),
    sort: search.sort === 'name' ? undefined : oneOf(directorySorts, search.sort),
    gone: search.gone === 'true' ? 'true' : undefined,
    cursor: typeof search.cursor === 'string' && cursor.test(search.cursor) ? search.cursor : undefined,
  };
}

// `cursor` is the generation the next page of builds starts below.
export type ProcessingSearch = { cursor?: string };
export const processingSearch = (search: Record<string, unknown>): ProcessingSearch => ({
  cursor: typeof search.cursor === 'string' && /^\d{1,19}$/.test(search.cursor) ? search.cursor : undefined,
});
