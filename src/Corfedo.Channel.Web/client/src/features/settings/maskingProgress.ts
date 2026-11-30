import type { BrowserBuildInputProgress } from '../../api/generated';

const count = new Intl.NumberFormat('en-US');

/** The progress sentence parts, or none when every repository is current. */
export function progressParts(progress: BrowserBuildInputProgress) {
  const [current, total, pending, failed, paused] = [
    progress.current,
    progress.total,
    progress.pending,
    progress.failed,
    progress.paused,
  ].map(Number);
  if (current >= total) return undefined;
  return {
    done: `Updating repositories: ${count.format(current)} of ${count.format(total)} done.`,
    pending: pending > 0 ? `${count.format(pending)} waiting or in progress` : undefined,
    failed: failed > 0 ? `${count.format(failed)} failed` : undefined,
    paused: paused > 0 ? `${count.format(paused)} paused` : undefined,
  };
}
