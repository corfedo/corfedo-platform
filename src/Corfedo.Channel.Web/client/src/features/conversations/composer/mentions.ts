/** A typed `@` mention: the `@` at `start`, then `query` up to the caret. */
export type Mention = { start: number; query: string };

const maximumQuery = 200;

/** The mention the caret is in: an `@` at the start of the text or after whitespace, followed by text without whitespace up to the caret. */
export function mentionAt(text: string, caret: number): Mention | undefined {
  const before = text.slice(Math.max(0, caret - maximumQuery - 1), caret);
  const match = /(?:^|\s)@(\S*)$/.exec(before);
  if (!match) return undefined;
  const start = caret - match[1].length - 1;
  return start === 0 || /\s/.test(text[start - 1]) ? { start, query: match[1] } : undefined;
}

/** The text without the mention's `@query`, and where the caret goes. */
export function removeMention(text: string, mention: Mention): { text: string; caret: number } {
  const end = mention.start + 1 + mention.query.length;
  return { text: text.slice(0, mention.start) + text.slice(end), caret: mention.start };
}

/** The text without the first occurrence of `pasted`, keeping one space where it stood between words. */
export function withoutPasted(text: string, pasted: string): string {
  const index = text.indexOf(pasted);
  if (index < 0) return text;
  const before = text.slice(0, index),
    after = text.slice(index + pasted.length);
  return / $/.test(before) && /^ /.test(after) ? before + after.slice(1) : before + after;
}

/**
 * What a forge link names. `name` is the repository's path on the forge, so `${host}/${name}` is its canonical name. `kind` is
 * `path` when the link does not say whether the path is a file or a directory. `ref` is the branch, tag or commit in the link.
 */
export type ForgeLink = {
  host: string;
  name: string;
  kind: 'repository' | 'directory' | 'file' | 'path';
  ref?: string;
  path?: string;
  lines?: [number, number];
};

const lineAnchor = /^#(?:L(\d+)(?:-L?(\d+))?|lines-(\d+)(?::(\d+))?)$/;

function lineRange(first?: string, last?: string): [number, number] | undefined {
  const start = Number(first),
    end = last === undefined ? start : Number(last);
  return Number.isSafeInteger(start) && Number.isSafeInteger(end) && start >= 1 && end >= start ? [start, end] : undefined;
}

/**
 * Parses a repository, directory or file link in the shapes of the forges' web views: GitHub `/blob|tree/<ref>/<path>`, GitLab
 * `/-/blob|tree/<ref>/<path>`, Gitea and Forgejo `/src/branch|commit|tag/<ref>/<path>`, Bitbucket Cloud `/src/<ref>/<path>` and
 * Azure DevOps `/<organization>/<project>/_git/<repository>?path=…&version=…`. Line ranges come from `#L10-L20`, `#L10-20`,
 * `#lines-10:20` or Azure DevOps' `line` and `lineEnd`. A ref is one path segment, so a branch name containing `/` splits wrongly.
 */
export function parseForgeLink(text: string): ForgeLink | undefined {
  const value = text.trim();
  // URL parsing resolves `.` and `..` segments, so a link containing them is not read as the path it resolves to.
  if (!/^https?:\/\/\S+$/i.test(value) || value.length > 2048 || /\/\.\.?(?=[/?#]|$)/.test(value)) return undefined;
  let url: URL;
  try {
    url = new URL(value);
  } catch {
    return undefined;
  }
  if (url.username || url.password) return undefined;
  let segments: string[];
  try {
    segments = url.pathname.split('/').filter(Boolean).map(decodeURIComponent);
  } catch {
    return undefined;
  }
  const host = url.host.toLowerCase();
  const anchor = lineAnchor.exec(url.hash);
  const lines = anchor ? lineRange(anchor[1] ?? anchor[3], anchor[2] ?? anchor[4]) : undefined;
  const at = (name: string[], kind: 'directory' | 'file' | 'path', ref: string | undefined, rest: string[]): ForgeLink | undefined => {
    if (name.length < 2 || !ref) return undefined;
    if (rest.length === 0) return { host, name: name.join('/'), kind: 'repository', ref };
    const file = kind === 'file' || (kind === 'path' && !!lines);
    return { host, name: name.join('/'), kind: file ? 'file' : kind, ref, path: rest.join('/'), lines: file ? lines : undefined };
  };

  const git = segments.indexOf('_git');
  if (git === 2 && segments.length === 4) {
    const path = (url.searchParams.get('path') ?? '').split('/').filter(Boolean);
    const version = url.searchParams.get('version') ?? '';
    const ref = /^G[BCT]./.test(version) ? version.slice(2) : 'HEAD';
    const range = lineRange(url.searchParams.get('line') ?? undefined, url.searchParams.get('lineEnd') ?? undefined);
    const link = at([segments[0], segments[1], segments[3]], range ? 'file' : 'path', ref, path);
    return link && range && link.kind === 'file' ? { ...link, lines: range } : link;
  }
  if (git >= 0) return undefined;
  const dash = segments.indexOf('-');
  if (dash >= 2 && (segments[dash + 1] === 'blob' || segments[dash + 1] === 'tree'))
    return at(segments.slice(0, dash), segments[dash + 1] === 'blob' ? 'file' : 'directory', segments[dash + 2], segments.slice(dash + 3));
  const view = segments.findIndex((segment, index) => index >= 2 && (segment === 'blob' || segment === 'tree' || segment === 'src'));
  if (view < 0) {
    const name = segments.map((segment, index) => (index === segments.length - 1 ? segment.replace(/\.git$/i, '') : segment));
    return name.length >= 2 && !url.search && !url.hash ? { host, name: name.join('/'), kind: 'repository' } : undefined;
  }
  if (segments[view] !== 'src')
    return at(segments.slice(0, view), segments[view] === 'blob' ? 'file' : 'directory', segments[view + 1], segments.slice(view + 2));
  const gitea = ['branch', 'commit', 'tag'].includes(segments[view + 1]);
  return at(segments.slice(0, view), 'path', segments[view + (gitea ? 2 : 1)], segments.slice(view + (gitea ? 3 : 2)));
}
