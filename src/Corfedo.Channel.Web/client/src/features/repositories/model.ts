import type {
  BrowserRepositoryBuild,
  BrowserRepositoryBuildState,
  BrowserRepositoryDirectoryEntry,
  BrowserRepositoryDirectorySummary,
  BrowserRepositoryIndexingPhase,
  BrowserRepositoryStatus,
} from '../../api/generated';
import type { MarkName } from '../../components/corfedo/brand/marks';

/** Searchable first, then the reasons a repository is not searchable. */
export const statuses: readonly BrowserRepositoryStatus[] = ['Searchable', 'Unavailable', 'Indexing', 'Failed', 'NotIndexed'];
/** URL tokens of the statuses, in the same order. */
export const statusTokens = ['searchable', 'unavailable', 'indexing', 'failed', 'not-indexed'] as const;
export type StatusToken = (typeof statusTokens)[number];
export const statusOfToken = (token: StatusToken) => statuses[statusTokens.indexOf(token)];
export const tokenOfStatus = (status: BrowserRepositoryStatus) => statusTokens[statuses.indexOf(status)];

export const buildStates: readonly BrowserRepositoryBuildState[] = ['InProgress', 'Failed'];
/** URL tokens of the build states, in the same order. */
export const buildTokens = ['in-progress', 'failed'] as const;
export type BuildToken = (typeof buildTokens)[number];
export const buildOfToken = (token: BuildToken) => buildStates[buildTokens.indexOf(token)];
export const tokenOfBuild = (state: BrowserRepositoryBuildState) => buildTokens[buildStates.indexOf(state)];

/** Status filter choices: searchable, or why not. */
export const statusLabels: Record<BrowserRepositoryStatus, string> = {
  Searchable: 'Searchable',
  Unavailable: 'Unavailable',
  Indexing: 'Indexing',
  Failed: 'Indexing failed',
  NotIndexed: 'Not indexed',
};
/** Why a repository is or is not searchable, shown when pointing at its status. */
export const statusDescriptions: Record<BrowserRepositoryStatus, string> = {
  Searchable: 'Search uses the indexed commit.',
  Unavailable: 'Indexed, but search cannot reach the index right now.',
  Indexing: 'The first index is being prepared.',
  Failed: 'Indexing failed before the first index was ready.',
  NotIndexed: 'Not indexed yet.',
};
/** Build state filter choices. */
export const buildLabels: Record<BrowserRepositoryBuildState, string> = { InProgress: 'In progress', Failed: 'Failed' };
export const phaseLabels: Record<BrowserRepositoryIndexingPhase, string> = {
  Queued: 'Queued',
  Fetching: 'Fetching',
  Extracting: 'Extracting',
  Indexing: 'Building index',
  Uploading: 'Uploading',
  Reporting: 'Finishing',
  Publishing: 'Publishing',
};

// Indexing is on unless `indexingEnabled` is false; a saved context's repositories do not say.
type Indexed = { status: BrowserRepositoryStatus; build?: BrowserRepositoryBuild | null; indexingEnabled?: boolean };

/**
 * A short note beside the status: Indexing off while indexing is turned off; for a searchable repository, its next index being prepared with
 * the phase, or failed; otherwise why it is not searchable, with the first index's phase while it is prepared.
 */
export function statusNote({ status, build, indexingEnabled }: Indexed) {
  if (indexingEnabled === false) return 'Indexing off';
  if (status === 'Searchable')
    return !build
      ? undefined
      : build.state === 'Failed'
        ? 'Update failed'
        : `Updating: ${phaseLabels[build.phase ?? 'Queued'].toLowerCase()}`;
  return status === 'Indexing' ? `Indexing: ${phaseLabels[build?.phase ?? 'Queued'].toLowerCase()}` : statusLabels[status];
}

/** Why a repository is or is not searchable, and for a searchable one what happens to its next index. */
export function statusDescription({ status, build, indexingEnabled }: Indexed) {
  if (indexingEnabled === false)
    return status === 'Searchable'
      ? 'Search uses the indexed commit. Indexing is turned off, so newer commits are not indexed.'
      : status === 'Unavailable'
        ? `${statusDescriptions.Unavailable} Indexing is turned off.`
        : 'Indexing is turned off for this repository.';
  const update =
    status !== 'Searchable' || !build
      ? ''
      : build.state === 'Failed'
        ? ' Indexing a newer commit failed.'
        : ' A newer commit is being indexed.';
  return statusDescriptions[status] + update;
}

/** A current build is preparing; the directory and repository read refresh while one is. */
export const inProgress = (entry: { build?: BrowserRepositoryBuild | null }) => entry.build?.state === 'InProgress';

/** The canonical name without its forge host: owner/name, or the nested namespace and name. */
export function repositoryPath(entry: Pick<BrowserRepositoryDirectoryEntry, 'name' | 'forgeHost'>) {
  return entry.name.startsWith(`${entry.forgeHost}/`) ? entry.name.slice(entry.forgeHost.length + 1) : entry.name;
}

const providerMarks: Record<string, MarkName> = {
  GitHub: 'github',
  GitLab: 'gitlab',
  Gitea: 'gitea',
  Forgejo: 'forgejo',
  BitbucketCloud: 'bitbucket',
  AzureDevOps: 'azure-devops',
  Gerrit: 'gerrit',
};
/** The forge logo for a repository's provider; providers without a mark use a generic icon. */
export const providerMark = (provider: string): MarkName | undefined => providerMarks[provider];

/** A byte count in B, KB or MB. */
export const fileSize = (bytes: number) =>
  bytes < 1024 ? `${bytes} B` : bytes < 1024 * 1024 ? `${(bytes / 1024).toFixed(1)} KB` : `${(bytes / 1024 / 1024).toFixed(1)} MB`;

export const shortCommit = (commit: string) => commit.slice(0, 7);
/** A build's ref selector that names a commit rather than a branch or tag. */
export const isCommitRef = (ref: string) => /^([0-9a-f]{40}|[0-9a-f]{64})$/i.test(ref);
/** A branch or tag ref without its `refs/heads/` or `refs/tags/` prefix. */
export const refName = (ref: string) => ref.replace(/^refs\/(heads|tags)\//, '');
/** An index configuration's ref selector: the default branch for HEAD, a branch or tag name, or a pinned commit. */
export const refSelectorLabel = (ref: string) =>
  ref === 'HEAD' ? 'Default branch' : isCommitRef(ref) ? `Commit ${ref.slice(0, 12)}` : refName(ref);

/** The canonical name: the forge origin without scheme or trailing slash, "/", the current name. */
export function canonicalName(forgeOrigin: string, name: string) {
  const scheme = forgeOrigin.indexOf('://');
  return `${forgeOrigin.slice(scheme < 0 ? 0 : scheme + 3).replace(/\/+$/, '')}/${name}`;
}
export function forgeHostOf(forgeOrigin: string) {
  try {
    return new URL(forgeOrigin).hostname;
  } catch {
    return forgeOrigin;
  }
}
const providerNames: Record<string, string> = {
  GitHub: 'GitHub',
  GitLab: 'GitLab',
  BitbucketCloud: 'Bitbucket',
  Gitea: 'Gitea',
  Forgejo: 'Forgejo',
  AzureDevOps: 'Azure DevOps',
};
/** The forge's product name for "Open on …"; generic Git servers have no web view. */
export const providerName = (provider: string) => providerNames[provider];

export const isMarkdown = (path: string) => /\.(md|markdown|mdown|mkdn)$/i.test(path);

/**
 * A link or image target in a repository document resolved to a repository path: relative to the document's directory, or to the
 * root when it starts with "/". Query and fragment are dropped. Undefined for targets outside the repository.
 */
export function resolveRepositoryPath(documentPath: string, target: string): string | undefined {
  const path = target.split(/[?#]/)[0];
  if (!path) return undefined;
  let decoded: string;
  try {
    decoded = decodeURIComponent(path);
  } catch {
    return undefined;
  }
  const segments = decoded.startsWith('/') ? [] : documentPath.split('/').slice(0, -1);
  for (const segment of decoded.split('/')) {
    if (segment === '' || segment === '.') continue;
    if (segment === '..') {
      if (segments.length === 0) return undefined;
      segments.pop();
    } else segments.push(segment);
  }
  return segments.length ? segments.join('/') : undefined;
}

const rasterTypes: Record<string, string> = {
  png: 'image/png',
  jpg: 'image/jpeg',
  jpeg: 'image/jpeg',
  gif: 'image/gif',
  webp: 'image/webp',
  avif: 'image/avif',
};
/** The media type of a raster image path; SVG and other formats are not rendered inline. */
export const rasterType = (path: string) => rasterTypes[path.split('.').pop()?.toLowerCase() ?? ''];

/** The repository summary as totals. */
export function reach(summary: BrowserRepositoryDirectorySummary) {
  const count = (status: BrowserRepositoryStatus) => Number(summary.statuses.find((entry) => entry.status === status)?.repositories ?? 0);
  return { total: Number(summary.total), searchable: count('Searchable'), notIndexed: count('NotIndexed') };
}
