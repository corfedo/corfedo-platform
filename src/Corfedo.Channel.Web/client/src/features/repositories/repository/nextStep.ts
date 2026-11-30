import type { BrowserBuildFailureReason, BrowserIndexBuildEntry, BrowserRepository } from '../../../api/generated';
import { inProgress } from '../model';

/** What keeps the repository from being indexed at its latest commit, or the build preparing it. */
export type NextStep =
  | { kind: 'paused' }
  | { kind: 'noSource' }
  | { kind: 'preparing' }
  | { kind: 'unavailable' }
  | { kind: 'failed'; atLatestCommit: boolean; failure?: BrowserBuildFailureReason }
  | { kind: 'notIndexed' };

/**
 * The one condition the repository's overview states. Blockers that a new build cannot overcome come first: indexing turned off, then no
 * linked source able to provide the repository (`usable` is undefined while the sources are unknown). A preparing build comes before a
 * failure, which names the reason of the current build, the newest one listed; a published build that search cannot reach comes after.
 */
export function nextStep(
  repository: Pick<BrowserRepository, 'status' | 'build' | 'indexingEnabled' | 'failedAtLatestCommit'>,
  usable: boolean | undefined,
  latest?: Pick<BrowserIndexBuildEntry, 'status' | 'failure'>,
): NextStep | undefined {
  if (!repository.indexingEnabled) return { kind: 'paused' };
  if (usable === false) return { kind: 'noSource' };
  if (inProgress(repository)) return { kind: 'preparing' };
  if (repository.build?.state === 'Failed')
    return {
      kind: 'failed',
      atLatestCommit: repository.failedAtLatestCommit,
      failure: latest?.status === 'Failed' ? (latest.failure ?? undefined) : undefined,
    };
  if (repository.status === 'Unavailable') return { kind: 'unavailable' };
  if (repository.status === 'NotIndexed') return { kind: 'notIndexed' };
  return undefined;
}
