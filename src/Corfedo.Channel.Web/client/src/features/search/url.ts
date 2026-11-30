/*
 * Search page URL state. Only submitted state is in the URL; `q`
 * holds the query with its scope and filters. Invalid values are dropped to their defaults.
 */
export type SearchParams = {
  q?: string;
  page?: string;
  preview?: string;
};

const maximumQuery = 4096;
const id = /^[1-9][0-9]{0,18}$/;
const continuation = /^[A-Za-z0-9_-]{1,1024}$/;
const token = /^[a-z]{1,16}\.[A-Za-z0-9_-]{1,2030}$/;
const commit = /^[0-9a-f]{7,64}$/;

const text = (value: unknown) => (typeof value === 'string' ? value : undefined);

export function searchParams(search: Record<string, unknown>): SearchParams {
  const q = text(search.q)?.trim();
  const page = text(search.page);
  const preview = text(search.preview);
  return {
    q: q && q.length <= maximumQuery ? q : undefined,
    page: q && page && continuation.test(page) ? page : undefined,
    preview: preview && token.test(preview) && decodePreview(preview) ? preview : undefined,
  };
}

/** UTF-8 text as base64url without padding, and back; undefined for text that does not decode. */
export const base64url = {
  encode: (value: string) =>
    btoa(String.fromCharCode(...new TextEncoder().encode(value)))
      .replace(/\+/g, '-')
      .replace(/\//g, '_')
      .replace(/=+$/, ''),
  decode: (value: string) => {
    try {
      return new TextDecoder('utf-8', { fatal: true }).decode(
        Uint8Array.from(atob(value.replace(/-/g, '+').replace(/_/g, '/')), (char) => char.charCodeAt(0)),
      );
    } catch {
      return undefined;
    }
  },
};

/**
 * What the preview shows: a source range of a file (the top of the file without `lines`), a directory's listing (the repository root
 * for an empty path) or a repository. A source or directory target with `commit` reads at that commit; without it, at the published
 * build.
 */
export type PreviewTarget =
  | { kind: 'source'; repositoryId: string; path: string; lines?: [number, number]; commit?: string }
  | { kind: 'directory'; repositoryId: string; path: string; commit?: string }
  | { kind: 'repository'; repositoryId: string };

/** The reference token for the `preview` parameter: the kind, then base64url of its identity fields. */
export function previewToken(target: PreviewTarget) {
  const identity =
    target.kind === 'source'
      ? { r: target.repositoryId, p: target.path, l: target.lines, c: target.commit }
      : target.kind === 'directory'
        ? { r: target.repositoryId, p: target.path, c: target.commit }
        : { r: target.repositoryId };
  return `${target.kind}.${base64url.encode(JSON.stringify(identity))}`;
}

export function decodePreview(value: string | undefined): PreviewTarget | undefined {
  const [kind, encoded] = value?.split('.') ?? [];
  if (!encoded || value!.length > 2048) return undefined;
  let identity: unknown;
  try {
    identity = JSON.parse(base64url.decode(encoded) ?? '');
  } catch {
    return undefined;
  }
  if (typeof identity !== 'object' || identity === null) return undefined;
  const { r, p, l, c } = identity as Record<string, unknown>;
  if (typeof r !== 'string' || !id.test(r)) return undefined;
  if (c !== undefined && (typeof c !== 'string' || !commit.test(c))) return undefined;
  const pinned = c === undefined ? {} : { commit: c };
  if (kind === 'source' && typeof p === 'string' && p) {
    if (l === undefined) return { kind: 'source', repositoryId: r, path: p, ...pinned };
    if (Array.isArray(l) && l.length === 2 && l.every((line) => Number.isInteger(line) && line >= 1) && l[0] <= l[1])
      return { kind: 'source', repositoryId: r, path: p, lines: [l[0], l[1]], ...pinned };
  }
  if (kind === 'directory' && typeof p === 'string') return { kind: 'directory', repositoryId: r, path: p, ...pinned };
  if (kind === 'repository') return { kind: 'repository', repositoryId: r };
  return undefined;
}
